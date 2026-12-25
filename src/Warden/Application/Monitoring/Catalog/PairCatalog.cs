using Microsoft.Extensions.Options;
using Warden.Application.Configuration;

namespace Warden.Application.Monitoring;

/// <summary>
/// The pairs that Warden monitors. They are saved in their own file and can be added and removed while Warden is running,
/// for example in the dashboard. A change is saved first, so it is never lost and never only half done.
/// Several threads may use this class at the same time.
/// </summary>
public sealed class PairCatalog(IPairStore store, IPairMonitoring monitoring, IOptions<MonitorSettings> options,
    MonitorSettingsValidator validator, StatusFeed feed, ILogger<PairCatalog> logger)
{
    private readonly SemaphoreSlim _changing = new(initialCount: 1);
    private IReadOnlyList<MonitorPairConfig> _pairs = [];
    private string? _removedPair; // Only while its monitoring is being stopped

    /// <summary>
    /// All pairs in the order in which they were added. A pair stays in this list until its monitoring has been stopped.
    /// </summary>
    public IReadOnlyList<MonitorPairConfig> Pairs => Volatile.Read(ref _pairs);

    /// <summary>
    /// Returns true while the pair is being removed. Its monitoring has not been stopped yet.
    /// </summary>
    public bool IsBeingRemoved(string pairName) => string.Equals(Volatile.Read(ref _removedPair), pairName, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns the pair with this name, or null if there is none. Upper and lower case do not matter.
    /// </summary>
    public MonitorPairConfig? Find(string pairName) => Pairs.FirstOrDefault(pair => pair.Name.Equals(pairName, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Loads the saved pairs when Warden starts. Before the first change, there are none. Then, the pairs in appsettings.json are used
    /// and saved, so an update from a version without the dashboard keeps all pairs. Has to be called before all other methods.
    /// </summary>
    /// <exception cref="InvalidOperationException">The saved pairs cannot be read or contain mistakes. Warden must not start then.</exception>
    public async Task LoadAsync(CancellationToken ct)
    {
        IReadOnlyList<MonitorPairConfig>? savedPairs;
        try
        {
            savedPairs = await store.LoadAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"{store.Location} cannot be read ({ex.Message}). Correct it while Warden is stopped, "
                + "or restore it from a backup. Without this file, Warden would not know which services it has to monitor.", ex);
        }

        List<MonitorPairConfig> settingsPairs = options.Value.MonitorPairs;
        IReadOnlyList<MonitorPairConfig> pairs = savedPairs ?? settingsPairs;
        IReadOnlyList<string> errors = validator.ValidatePairs(pairs);
        if (errors.Count > 0)
            throw new InvalidOperationException($"{store.Location} contains mistakes. Correct them while Warden is stopped: {string.Join(" ", errors)}");

        if (savedPairs is null && settingsPairs.Count > 0)
            await MoveSettingsPairsAsync(settingsPairs);
        else if (savedPairs is not null && settingsPairs.Count > 0)
            logger.LogWarning("appsettings.json still contains MonitorPairs. They are ignored, because the pairs are managed in the dashboard "
                + "and saved in {Location}. Remove MonitorPairs from appsettings.json.", store.Location);

        Volatile.Write(ref _pairs, pairs);
    }

    /// <summary>
    /// Adds a pair and starts to monitor it at once. The pair is checked like all pairs when Warden starts.
    /// </summary>
    /// <param name="pair">Must not be changed afterwards.</param>
    /// <param name="user">Who adds the pair, for the log.</param>
    /// <returns>All mistakes, or nothing if the pair has been added.</returns>
    public async Task<IReadOnlyList<string>> AddAsync(MonitorPairConfig pair, string user)
    {
        await _changing.WaitAsync();
        try
        {
            IReadOnlyList<MonitorPairConfig> pairs = [.. Pairs, pair];
            IReadOnlyList<string> errors = validator.ValidatePairs(pairs);
            if (errors.Count > 0)
                return errors;

            if (await TrySaveAsync(pairs) is { } saveError)
                return [saveError];

            Volatile.Write(ref _pairs, pairs);
            logger.LogInformation("Pair '{PairName}' has been added by {User}.", pair.Name, user);
            monitoring.Start(pair);
            return [];
        }
        finally
        {
            _changing.Release();
            feed.Notify();
        }
    }

    /// <summary>
    /// Removes a pair and waits until its monitoring has been stopped. A running switch between its services is completed first,
    /// which can take some minutes. Afterwards, the services stay as they are. Until then, other changes have to wait.
    /// </summary>
    /// <param name="user">Who removes the pair, for the log.</param>
    /// <returns>All mistakes, or nothing if the pair has been removed.</returns>
    public async Task<IReadOnlyList<string>> RemoveAsync(string pairName, string user)
    {
        await _changing.WaitAsync();
        try
        {
            if (Find(pairName) is not { } pair)
                return [$"There is no pair '{pairName}'."];

            IReadOnlyList<MonitorPairConfig> pairs = [.. Pairs.Where(other => other != pair)];
            if (await TrySaveAsync(pairs) is { } saveError)
                return [saveError];

            logger.LogInformation("Pair '{PairName}' is removed by {User}. Warden completes a running switch and then stops monitoring it.", pair.Name, user);
            Volatile.Write(ref _removedPair, pair.Name);
            feed.Notify();
            await monitoring.StopAsync(pair.Name);

            Volatile.Write(ref _pairs, pairs);
            logger.LogInformation("Pair '{PairName}' has been removed. Warden no longer starts or stops its services.", pair.Name);
            return [];
        }
        finally
        {
            Volatile.Write(ref _removedPair, null);
            _changing.Release();
            feed.Notify();
        }
    }

    /// <summary>
    /// Changes whether and to whom the alerts of a pair are sent by email. The monitoring goes on without a break. The next attempt
    /// to send an email uses the new settings, also for emails that are already waiting, for example for the mail server.
    /// </summary>
    /// <param name="change">Is applied to the emails that are saved now, so other changes in the meantime are kept.</param>
    /// <param name="user">Who changes the emails, for the log.</param>
    /// <returns>All mistakes, or nothing if the emails have been changed.</returns>
    public async Task<IReadOnlyList<string>> ChangeEmailsAsync(string pairName, EmailChange change, string user)
    {
        await _changing.WaitAsync();
        try
        {
            if (Find(pairName) is not { } pair)
                return [$"There is no pair '{pairName}'."];

            MonitorPairConfig changed = change.ApplyTo(pair);
            IReadOnlyList<MonitorPairConfig> pairs = [.. Pairs.Select(other => other == pair ? changed : other)];
            IReadOnlyList<string> errors = validator.ValidatePairs(pairs);
            if (errors.Count > 0)
                return errors;

            if (await TrySaveAsync(pairs) is { } saveError)
                return [saveError];

            Volatile.Write(ref _pairs, pairs);

            // The log only gets the number of addresses, because they belong to people.
            logger.LogInformation("The emails of pair '{PairName}' have been changed by {User}: {Emails}, {Recipients} in {Field}.", pair.Name, user,
                changed.SendEmails ? "on" : "off", changed.EmailRecipients.Count == 0 ? "to Smtp:ToEmail" : $"to {changed.EmailRecipients.Count} addresses",
                changed.EmailRecipientField);
            return [];
        }
        finally
        {
            _changing.Release();
            feed.Notify();
        }
    }

    /// <summary>
    /// Saves the pairs from appsettings.json. If this fails, they are still monitored, and the next start tries again.
    /// </summary>
    private async Task MoveSettingsPairsAsync(IReadOnlyList<MonitorPairConfig> pairs)
    {
        try
        {
            await store.SaveAsync(pairs);
            logger.LogInformation("The pairs from appsettings.json are now saved in {Location}. From now on, they are managed in the dashboard, "
                + "and MonitorPairs in appsettings.json is ignored.", store.Location);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The pairs from appsettings.json cannot be saved in {Location} ({Error}). Warden monitors them nevertheless. "
                + "They are saved with the next change in the dashboard, or after the next start.", store.Location, ex.Message);
        }
    }

    /// <summary>
    /// Saves the pairs. If this fails, nothing has changed.
    /// </summary>
    /// <returns>The mistake, or null if the pairs have been saved.</returns>
    private async Task<string?> TrySaveAsync(IReadOnlyList<MonitorPairConfig> pairs)
    {
        try
        {
            await store.SaveAsync(pairs);
            return null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The pairs cannot be saved in {Location} ({Error}). Nothing has changed.", store.Location, ex.Message);
            return $"The pairs cannot be saved ({ex.Message}). Nothing has changed.";
        }
    }
}

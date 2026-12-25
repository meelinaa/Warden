using System.Runtime.ExceptionServices;
using Warden.Application.Configuration;
using Warden.Application.Storage;

namespace Warden.Application.Monitoring;

/// <summary>
/// Runs a <see cref="PairRunner"/> for each pair, also for pairs that are added while Warden is running. Each pair is monitored
/// on its own, so an error in one pair does not affect the others. Several threads may use this class at the same time.
/// </summary>
public sealed class PairSupervisor(PairRunnerFactory runnerFactory, PairManager pairManager, Checkpoints checkpoints, StatusFeed feed,
    ILogger<PairSupervisor> logger) : IPairMonitoring
{
    /// <summary>
    /// Why the history of a pair has a gap.
    /// </summary>
    private const string RestartReason = "Warden has been restarted.";
    private const string AddedReason = "The pair has been added again.";

    private readonly Lock _lock = new();
    private readonly Dictionary<string, MonitoredPair> _pairs = [with(StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// Pairs that were removed before Warden started to monitor. The list of pairs could still contain them for a moment.
    /// </summary>
    private readonly HashSet<string> _removedBeforeStart = [with(StringComparer.OrdinalIgnoreCase)];
    private readonly TaskCompletionSource<ExceptionDispatchInfo> _allFailed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationToken? _stopping; // Null until RunAsync starts
    private Func<IReadOnlyList<MonitorPairConfig>> _getPairs = () => [];

    /// <summary>
    /// Monitors the pairs until Warden is stopped, and then waits until the monitoring of all pairs has ended.
    /// Pairs that are added in the meantime are monitored as well.
    /// </summary>
    /// <param name="getPairs">Returns the pairs that are configured now.</param>
    /// <param name="stoppingToken">Cancelled when Warden is stopped.</param>
    /// <exception cref="Exception">No pair can be monitored. Warden then ends with an error instead of running without a purpose.</exception>
    public async Task RunAsync(Func<IReadOnlyList<MonitorPairConfig>> getPairs, CancellationToken stoppingToken)
    {
        lock (_lock)
        {
            _stopping = stoppingToken;
            _getPairs = getPairs;

            // Within the lock, so a pair that is added or removed at the same time is started exactly once, or not at all.
            foreach (MonitorPairConfig pair in getPairs().Where(pair => !_removedBeforeStart.Contains(pair.Name)))
                StartLocked(pair, RestartReason);
        }

        TaskCompletionSource stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using (stoppingToken.Register(stopped.SetResult))
            await Task.WhenAny(stopped.Task, _allFailed.Task);

        Task[] monitoring;
        lock (_lock)
            monitoring = [.. _pairs.Values.Select(pair => pair.Monitoring)];

        await Task.WhenAll(monitoring); // They do not throw, because their errors are logged.

        if (_allFailed.Task.IsCompleted)
            (await _allFailed.Task).Throw();
    }

    /// <inheritdoc/>
    /// <remarks>Before Warden runs, this does nothing, because all configured pairs are started then.</remarks>
    public void Start(MonitorPairConfig pair)
    {
        lock (_lock)
        {
            _removedBeforeStart.Remove(pair.Name);
            if (_stopping is { IsCancellationRequested: false })
                StartLocked(pair, AddedReason);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// The pair begins from the start if it is added again, and the API no longer shows it. During a recovery, the main service
    /// is stopped again, like when Warden is stopped, so only the fallback keeps running.
    /// </remarks>
    public async Task StopAsync(string pairName)
    {
        MonitoredPair? pair;
        lock (_lock)
        {
            if (!_pairs.TryGetValue(pairName, out pair) && _stopping is null)
                _removedBeforeStart.Add(pairName);
        }

        if (pair is null)
            return;

        pair.IsRemoved = true;
        await pair.Stop.CancelAsync();
        await pair.Monitoring;

        lock (_lock)
            _pairs.Remove(pairName);

        pair.Stop.Dispose();
        pairManager.Remove(pairName);
        checkpoints.Forget(pairName);
        feed.Notify();
    }

    private void StartLocked(MonitorPairConfig pair, string startReason)
    {
        if (_pairs.ContainsKey(pair.Name))
            return;

        MonitoredPair monitored = new(CancellationTokenSource.CreateLinkedTokenSource(_stopping!.Value));
        _pairs[pair.Name] = monitored;

        // Some operations block their thread, for example starting a Windows service. Because of Task.Run, this does not delay the other pairs.
        monitored.Monitoring = Task.Run(() => MonitorAsync(pair, startReason, monitored));
    }

    /// <summary>
    /// Monitors a single pair and reports immediately if its monitoring ends with an error.
    /// </summary>
    private async Task MonitorAsync(MonitorPairConfig pair, string startReason, MonitoredPair monitored)
    {
        try
        {
            PairRunner runner = runnerFactory.Create(pair, startReason, () => GetCurrentSettings(pair));
            feed.Notify();
            await runner.RunAsync(monitored.Stop.Token, () => monitored.IsRemoved);
        }
        catch (Exception ex)
        {
            logger.LogCritical(ex, "Pair '{PairName}' is not monitored. Check its configuration.", pair.Name);
            pairManager.Remove(pair.Name); // The API must not show a pair that is not monitored.
            ReportFailure(pair.Name, ExceptionDispatchInfo.Capture(ex));
            feed.Notify();
        }
    }

    /// <summary>
    /// Returns the current settings of a pair. Its emails can be changed while it is monitored. While it is being removed, it is still in the list.
    /// </summary>
    private MonitorPairConfig GetCurrentSettings(MonitorPairConfig pair)
        => Volatile.Read(ref _getPairs)().FirstOrDefault(other => other.Name.Equals(pair.Name, StringComparison.OrdinalIgnoreCase)) ?? pair;

    /// <summary>
    /// If no pair can be monitored any more, Warden ends with an error.
    /// </summary>
    private void ReportFailure(string pairName, ExceptionDispatchInfo error)
    {
        lock (_lock)
        {
            if (_pairs.TryGetValue(pairName, out MonitoredPair? pair))
                pair.HasFailed = true;

            if (_pairs.Values.All(other => other.HasFailed))
                _allFailed.TrySetResult(error);
        }
    }

    private sealed class MonitoredPair(CancellationTokenSource stop)
    {
        public CancellationTokenSource Stop { get; } = stop;
        public Task Monitoring { get; set; } = Task.CompletedTask;
        public bool HasFailed { get; set; }

        /// <summary>
        /// Set before the monitoring is stopped, so it is read afterwards.
        /// </summary>
        public bool IsRemoved { get; set; }
    }
}

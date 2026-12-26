using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Options;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;

namespace Warden.Api.Dashboard;

/// <summary>
/// Changes the emails of a pair. Every change is saved at once. It only says what changes and is applied to the saved emails,
/// so two quick clicks do not undo each other.
/// </summary>
public sealed class EmailAlertsViewModel(PairCatalog catalog, IOptions<MonitorSettings> settings, AuthenticationStateProvider authentication, DashboardLogin login)
{
    private static readonly char[] Separators = [',', ';', ' ', '\t', '\r', '\n'];

    /// <summary>
    /// The settings of the pair when the page was rendered. It is only used if the pair is no longer in the list.
    /// </summary>
    public MonitorPairConfig Pair { get; set; } = new();

    /// <summary>
    /// The settings are read from the list of pairs, so a change is shown at once, before the page updates itself.
    /// </summary>
    public MonitorPairConfig Current => catalog.Find(Pair.Name) ?? Pair;

    /// <summary>
    /// Receives the emails of all pairs without own recipients.
    /// </summary>
    public string DefaultRecipient => settings.Value.Smtp.ToEmail;

    /// <summary>
    /// The addresses that are being entered. There can be several of them.
    /// </summary>
    public string NewRecipients { get; set; } = "";

    public IReadOnlyList<string> Errors { get; private set; } = [];

    public bool IsSaving { get; private set; }

    public Task ToggleAsync() => SaveAsync(new EmailChange(SendEmails: !Current.SendEmails));

    /// <summary>
    /// Adds the entered addresses that are not in the list yet.
    /// </summary>
    public async Task AddAsync()
    {
        MonitorPairConfig current = Current;
        string[] entered = [.. NewRecipients.Split(Separators, StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase)];
        string[] added = [.. entered.Where(address => !current.EmailRecipients.Contains(address, StringComparer.OrdinalIgnoreCase))];
        if (added.Length == 0)
        {
            Errors = [entered.Length == 0 ? "Enter an email address." : "This address is already in the list."];
            return;
        }

        if (await SaveAsync(new EmailChange(Add: added)))
            NewRecipients = "";
    }

    public Task RemoveAsync(string recipient) => SaveAsync(new EmailChange(Remove: [recipient]));

    public Task ChooseFieldAsync(EmailRecipientField field)
        => field == Current.EmailRecipientField ? Task.CompletedTask : SaveAsync(new EmailChange(RecipientField: field));

    /// <summary>
    /// Without a sign-in, only the number of addresses is shown, because they belong to people.
    /// </summary>
    public string DescribeRecipients()
    {
        MonitorPairConfig config = Current;
        string recipients = config.EmailRecipients.Count switch
        {
            0 => "the default address",
            1 => "1 own address",
            int count => $"{count} own addresses"
        };
        return $"They go to {recipients}{(config.EmailRecipientField == EmailRecipientField.Bcc ? " in Bcc" : "")}.";
    }

    /// <returns>True if the emails have been changed.</returns>
    private async Task<bool> SaveAsync(EmailChange change)
    {
        if (await SignedInUser.GetAsync(authentication, login) is not { } user)
        {
            Errors = ["Your sign-in has expired. Sign in again to change the emails."];
            return false;
        }

        IsSaving = true;
        Errors = await catalog.ChangeEmailsAsync(Pair.Name, change, user);
        IsSaving = false;
        return Errors.Count == 0;
    }
}

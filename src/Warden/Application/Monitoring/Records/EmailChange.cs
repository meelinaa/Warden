using Warden.Application.Configuration;

namespace Warden.Application.Monitoring;

/// <summary>
/// A change of the emails of a pair. It is applied to the emails that are saved at this moment, so two changes at almost the same time,
/// for example from two windows or two quick clicks, do not undo each other.
/// </summary>
/// <param name="SendEmails">Null: unchanged.</param>
/// <param name="Add">Addresses that are added at the end, unless they are already there. Upper and lower case do not matter.</param>
/// <param name="Remove">Addresses that are removed. Upper and lower case do not matter.</param>
/// <param name="RecipientField">Null: unchanged.</param>
public sealed record EmailChange(bool? SendEmails = null, IReadOnlyList<string>? Add = null, IReadOnlyList<string>? Remove = null,
    EmailRecipientField? RecipientField = null)
{
    /// <summary>
    /// Returns a copy of the pair with the changed emails. The pair itself is not changed.
    /// </summary>
    public MonitorPairConfig ApplyTo(MonitorPairConfig pair)
    {
        List<string> recipients = [.. pair.EmailRecipients.Where(recipient => !(Remove ?? []).Contains(recipient, StringComparer.OrdinalIgnoreCase))];
        foreach (string address in Add ?? [])
        {
            if (!recipients.Contains(address, StringComparer.OrdinalIgnoreCase))
                recipients.Add(address);
        }

        return pair.WithEmails(SendEmails ?? pair.SendEmails, recipients, RecipientField);
    }
}

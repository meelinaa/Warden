using System.Net.Mail;
using Microsoft.Extensions.Options;

namespace Warden.Application.Configuration;

/// <summary>
/// Checks the settings when Warden starts. A mistake stops the start with a clear message,
/// so it is not only noticed during an outage. All mistakes are reported together.
/// </summary>
public class MonitorSettingsValidator(bool isWindows) : IValidateOptions<MonitorSettings>
{
    private const int MaxIntervalSeconds = 24 * 60 * 60;

    /// <inheritdoc/>
    public ValidateOptionsResult Validate(string? name, MonitorSettings settings)
    {
        List<MonitorPairConfig> pairs = settings.MonitorPairs;
        List<string> errors =
        [
            .. CheckGeneralSettings(settings),
            .. pairs.SelectMany((pair, index) => CheckPair(pair, index, isWindows)),
            .. FindDuplicateNames(pairs),
            // Windows ignores the case of service names, but Docker distinguishes the case of container names.
            .. FindDuplicateTargets(pairs, MonitorTargetType.WindowsService, target => target.ServiceName, StringComparer.OrdinalIgnoreCase),
            .. FindDuplicateTargets(pairs, MonitorTargetType.Docker, target => target.ContainerName, StringComparer.Ordinal)
        ];

        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    private static IEnumerable<string> CheckGeneralSettings(MonitorSettings settings)
    {
        SmtpSettings smtp = settings.Smtp;

        if (settings.AlertCooldownMinutes < 0)
            yield return $"AlertCooldownMinutes must be at least 0, not {settings.AlertCooldownMinutes}.";

        if (string.IsNullOrWhiteSpace(smtp.Host))
            yield return "Smtp: Host is missing.";

        if (smtp.Port is < 1 or > 65535)
            yield return $"Smtp: Port must be between 1 and 65535, not {smtp.Port}.";

        if (!IsEmailAddress(smtp.FromEmail))
            yield return $"Smtp: FromEmail '{smtp.FromEmail}' is not a valid email address.";

        if (!IsEmailAddress(smtp.ToEmail))
            yield return $"Smtp: ToEmail '{smtp.ToEmail}' is not a valid email address.";

        if (!Enum.IsDefined(smtp.Security))
            yield return $"Smtp: Security '{smtp.Security}' is unknown. Valid values: {string.Join(", ", Enum.GetNames<SmtpSecurity>())}.";

        if (string.IsNullOrEmpty(smtp.Username) != string.IsNullOrEmpty(smtp.Password))
            yield return "Smtp: Username and Password must either both be set or both be empty.";
        else if (!string.IsNullOrEmpty(smtp.Password) && smtp.Security == SmtpSecurity.None)
            yield return "Smtp: With Security 'None', the password would be sent without encryption. Use StartTls or SslOnConnect.";
    }

    private static IEnumerable<string> CheckPair(MonitorPairConfig pair, int index, bool isWindows)
    {
        string label = GetLabel(pair, index);

        if (string.IsNullOrWhiteSpace(pair.Name))
            yield return $"{label}: Name is missing.";

        if (pair.HealthCheckIntervalSeconds is < 1 or > MaxIntervalSeconds)
            yield return $"{label}: HealthCheckIntervalSeconds must be between 1 and {MaxIntervalSeconds}, not {pair.HealthCheckIntervalSeconds}.";

        (string Setting, int Value)[] positiveSettings =
        [
            (nameof(pair.FailureThreshold), pair.FailureThreshold),
            (nameof(pair.RecoveryThreshold), pair.RecoveryThreshold),
            (nameof(pair.PendingTimeoutSeconds), pair.PendingTimeoutSeconds),
            (nameof(pair.RecoveryDelaySeconds), pair.RecoveryDelaySeconds)
        ];
        foreach ((string setting, int value) in positiveSettings.Where(entry => entry.Value < 1))
            yield return $"{label}: {setting} must be at least 1, not {value}.";

        if (pair.Main.GetTargetType() == MonitorTargetType.None)
            yield return $"{label}, Main: The type None is only allowed for the fallback.";

        foreach (string error in CheckTarget(pair.Main, $"{label}, Main", isWindows).Concat(CheckTarget(pair.Fallback, $"{label}, Fallback", isWindows)))
            yield return error;
    }

    private static IEnumerable<string> CheckTarget(MonitorTargetConfig target, string label, bool isWindows)
    {
        MonitorTargetType? type = target.GetTargetType();

        if (type is null)
            yield return $"{label}: The type '{target.Type}' is unknown. Valid types: {string.Join(", ", Enum.GetNames<MonitorTargetType>())}.";

        if (type == MonitorTargetType.WindowsService && !isWindows)
            yield return $"{label}: The type WindowsService is only available on Windows.";
        else if (type == MonitorTargetType.WindowsService && string.IsNullOrWhiteSpace(target.ServiceName))
            yield return $"{label}: ServiceName is missing.";

        if (type == MonitorTargetType.Docker && string.IsNullOrWhiteSpace(target.ContainerName))
            yield return $"{label}: ContainerName is missing.";

        if (type == MonitorTargetType.Ping && string.IsNullOrWhiteSpace(target.HealthCheckUrl))
            yield return $"{label}: HealthCheckUrl is missing.";
        else if (!string.IsNullOrWhiteSpace(target.HealthCheckUrl) && !IsHttpUrl(target.HealthCheckUrl))
            yield return $"{label}: HealthCheckUrl '{target.HealthCheckUrl}' is not valid. It must start with http:// or https://.";
    }

    /// <summary>
    /// The API finds pairs by their name, so it would only show one of several pairs with the same name.
    /// </summary>
    private static IEnumerable<string> FindDuplicateNames(IEnumerable<MonitorPairConfig> pairs)
        => pairs
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Name))
            .GroupBy(pair => pair.Name, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => $"The pair name '{group.Key}' is used {group.Count()} times. Each pair needs its own name. Upper and lower case do not matter.");

    /// <summary>
    /// A service or container that is used more than once would be started and stopped for different reasons.
    /// For example, a healthy pair would stop a fallback that another pair needs.
    /// </summary>
    private static IEnumerable<string> FindDuplicateTargets(IEnumerable<MonitorPairConfig> pairs, MonitorTargetType type,
        Func<MonitorTargetConfig, string?> getName, StringComparer comparer)
        => pairs
            .SelectMany((pair, index) => new[]
            {
                (Target: pair.Main, Label: $"{GetLabel(pair, index)}, Main"),
                (Target: pair.Fallback, Label: $"{GetLabel(pair, index)}, Fallback")
            })
            .Where(use => use.Target.GetTargetType() == type && !string.IsNullOrWhiteSpace(getName(use.Target)))
            .GroupBy(use => getName(use.Target), comparer)
            .Where(group => group.Count() > 1)
            .Select(group => $"'{group.Key}' is used more than once ({string.Join(" and ", group.Select(use => use.Label))}). "
                + "Each service and each container can only be used once. Otherwise, it would be started and stopped for different reasons.");

    private static string GetLabel(MonitorPairConfig pair, int index)
        => string.IsNullOrWhiteSpace(pair.Name) ? $"Pair number {index + 1}" : $"Pair '{pair.Name}'";

    private static bool IsHttpUrl(string url)
        => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    /// <summary>
    /// Returns true for a single address without a display name.
    /// </summary>
    private static bool IsEmailAddress(string? address)
        => MailAddress.TryCreate(address, out MailAddress? parsed) && parsed.Address == address;
}

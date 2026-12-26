using Warden.Application.Notifications;
using Warden.Infrastructure.Notifications;

namespace Warden.Setup;

/// <summary>
/// Adds the emails. <see cref="EmailStatus"/> sends them with <see cref="SmtpEmailNotifier"/> and remembers whether that worked.
/// </summary>
public static class NotificationSetup
{
    public static void AddNotifications(this WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<SmtpEmailNotifier>();
        builder.Services.AddSingleton(services => new EmailStatus(services.GetRequiredService<SmtpEmailNotifier>()));
        builder.Services.AddSingleton<IEmailNotifier>(services => services.GetRequiredService<EmailStatus>());
    }
}

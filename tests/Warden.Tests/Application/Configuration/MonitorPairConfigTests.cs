using Microsoft.Extensions.Configuration;
using Warden.Application.Configuration;
using Warden.Domain.StateMachine;

namespace Warden.Tests.Application.Configuration;

public class MonitorPairConfigTests
{
    // [R]IGHT: The settings are read from the configuration and passed on to the state machine
    [Fact]
    public void ToPolicy_ReturnsSettingsFromConfiguration()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MonitorPairs:0:Name"] = "OrderService",
                ["MonitorPairs:0:FailureThreshold"] = "5",
                ["MonitorPairs:0:RecoveryThreshold"] = "4",
                ["MonitorPairs:0:PendingTimeoutSeconds"] = "90",
                ["MonitorPairs:0:AutomaticRecovery"] = "false",
                ["MonitorPairs:0:RecoveryDelaySeconds"] = "300"
            })
            .Build();

        // Act
        var pair = Assert.Single(configuration.Get<MonitorSettings>()!.MonitorPairs);

        // Assert
        var expected = new PairPolicy
        {
            FailureThreshold = 5,
            RecoveryThreshold = 4,
            PendingTimeout = TimeSpan.FromSeconds(90),
            AutomaticRecovery = false,
            RecoveryDelay = TimeSpan.FromSeconds(300)
        };
        Assert.Equal(expected, pair.ToPolicy());
    }

    // [R]IGHT: The cooldown for alerts can be changed for all pairs
    [Theory]
    [InlineData(null, 10)]
    [InlineData("0", 0)]
    [InlineData("30", 30)]
    public void AlertCooldown_IsReadFromConfiguration(string? value, int expected)
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Smtp:Host"] = "localhost" })
            .AddInMemoryCollection(value is null ? [] : new Dictionary<string, string?> { ["AlertCooldownMinutes"] = value })
            .Build();

        // Act
        var settings = configuration.Get<MonitorSettings>()!;

        // Assert
        Assert.Equal(expected, settings.AlertCooldownMinutes);
    }

    // [B]OUNDARY: Without settings, a single failed check or a slow start must not cause a failover
    [Fact]
    public void ToPolicy_HasSafeDefaults()
    {
        // Act
        var policy = new MonitorPairConfig().ToPolicy();

        // Assert
        Assert.Equal(PairPolicy.Default, policy);
        Assert.Equal(3, policy.FailureThreshold);
        Assert.Equal(2, policy.RecoveryThreshold);
        Assert.Equal(TimeSpan.FromSeconds(60), policy.PendingTimeout);
        Assert.True(policy.AutomaticRecovery);
        Assert.Equal(TimeSpan.FromSeconds(60), policy.RecoveryDelay);
    }

    // [R]IGHT: The emails of a pair can be set in appsettings.json as well. Without settings, they go to Smtp:ToEmail.
    [Fact]
    public void Emails_AreReadFromConfiguration()
    {
        // Arrange
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["MonitorPairs:0:Name"] = "OrderService",
                ["MonitorPairs:0:SendEmails"] = "false",
                ["MonitorPairs:0:EmailRecipients:0"] = "ops@example.com",
                ["MonitorPairs:0:EmailRecipients:1"] = "dev@example.com",
                ["MonitorPairs:0:EmailRecipientField"] = "bcc",
                ["MonitorPairs:1:Name"] = "Payment"
            })
            .Build();

        // Act
        var pairs = configuration.Get<MonitorSettings>()!.MonitorPairs;

        // Assert
        Assert.False(pairs[0].SendEmails);
        Assert.Equal(["ops@example.com", "dev@example.com"], pairs[0].EmailRecipients);
        Assert.Equal(EmailRecipientField.Bcc, pairs[0].EmailRecipientField);
        Assert.True(pairs[1].SendEmails);
        Assert.Empty(pairs[1].EmailRecipients);
        Assert.Equal(EmailRecipientField.To, pairs[1].EmailRecipientField);
    }

    // [I]NVERSE: The settings of a pair are never changed, because the monitoring may read them at the same time. A change makes a copy.
    [Fact]
    public void WithEmails_ReturnsCopy_AndKeepsOriginal()
    {
        // Arrange
        var original = new MonitorPairConfig { Name = "Shop", FailureThreshold = 7, EmailRecipients = ["old@example.com"] };
        List<string> recipients = ["ops@example.com"];

        // Act
        var copy = original.WithEmails(sendEmails: false, recipients);
        recipients.Add("later@example.com");

        // Assert
        Assert.True(original.SendEmails);
        Assert.Equal(["old@example.com"], original.EmailRecipients);
        Assert.False(copy.SendEmails);
        Assert.Equal(["ops@example.com"], copy.EmailRecipients);
        Assert.Equal(("Shop", 7), (copy.Name, copy.FailureThreshold));
        Assert.Same(original.Main, copy.Main);
    }

    // [R]IGHT: Without a new choice, the copy keeps To or Bcc, so adding an address does not make the others visible
    [Theory]
    [InlineData(null, EmailRecipientField.Bcc)]
    [InlineData(EmailRecipientField.To, EmailRecipientField.To)]
    public void WithEmails_KeepsRecipientField_UnlessItIsGiven(EmailRecipientField? field, EmailRecipientField expected)
    {
        // Arrange
        var original = new MonitorPairConfig { Name = "Shop", EmailRecipientField = EmailRecipientField.Bcc };

        // Act
        var copy = original.WithEmails(sendEmails: true, ["ops@example.com"], field);

        // Assert
        Assert.Equal(expected, copy.EmailRecipientField);
        Assert.Equal(EmailRecipientField.Bcc, original.EmailRecipientField);
    }
}

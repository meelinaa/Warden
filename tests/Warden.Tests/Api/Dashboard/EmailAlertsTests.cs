using Bunit;
using Microsoft.AspNetCore.Components.Web;
using Warden.Api.Dashboard.Pages;
using Warden.Application.Configuration;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Api.Dashboard;

/// <summary>
/// Tests the emails of a pair on its page. The page updates itself, so it shows every change at once.
/// </summary>
public class EmailAlertsTests : DashboardTests
{
    private Task<IRenderedComponent<PairPage>> OpenAsync(bool sendEmails = true, params string[] recipients)
        => OpenAsync(sendEmails, EmailRecipientField.To, recipients);

    private Task<IRenderedComponent<PairPage>> OpenAsync(EmailRecipientField field, params string[] recipients)
        => OpenAsync(sendEmails: true, field, recipients);

    private async Task<IRenderedComponent<PairPage>> OpenAsync(bool sendEmails, EmailRecipientField field, string[] recipients)
    {
        var pair = TestPairs.Ping("Shop");
        pair.SendEmails = sendEmails;
        pair.EmailRecipients = [.. recipients];
        pair.EmailRecipientField = field;
        await UsePairsAsync(pair);
        Navigation.NavigateTo("pair?name=Shop");
        return Render<PairPage>();
    }

    private MonitorPairConfig Saved => Catalog.Find("Shop")!;

    private static string[] Recipients(IRenderedComponent<PairPage> page) => [.. page.FindAll(".recipients li span").Select(item => item.TextContent)];

    /// <summary>
    /// The text of the pressed button: To or Bcc.
    /// </summary>
    private static string ChosenField(IRenderedComponent<PairPage> page)
        => page.FindAll(".recipient-field button").Single(button => button.GetAttribute("aria-pressed") == "true").TextContent;

    private static Task ChooseAsync(IRenderedComponent<PairPage> page, string field)
        => ClickAsync(page, () => page.FindAll(".recipient-field button").Single(button => button.TextContent == field));

    private static void Enter(IRenderedComponent<PairPage> page, string text)
    {
        var input = page.Find("#new-recipients");
        input.Input(text);
        input.KeyDown(new KeyboardEventArgs { Key = "Enter" });
    }

    // [R]IGHT: Without a sign-in, the page shows whether emails are sent, but not to whom. The addresses belong to people.
    [Fact]
    public async Task ShowsNoAddresses_WithoutSignIn()
    {
        // Act
        var page = await OpenAsync(sendEmails: true, "ops@example.com", "dev@example.com");

        // Assert
        var emails = page.Find(".emails");
        Assert.Equal(("true", "true"), (emails.QuerySelector("[role=switch]")!.GetAttribute("aria-checked"), emails.QuerySelector("[role=switch]")!.GetAttribute("aria-disabled")));
        Assert.Equal("They go to 2 own addresses.", emails.QuerySelector(".recipients-default")!.TextContent);
        Assert.DoesNotContain("example.com", page.Markup);
        Assert.Contains("To change the emails,", emails.TextContent);
    }

    // [R]IGHT: Without a sign-in, the page also says whether the recipients see each other, but there is nothing to choose
    [Theory]
    [InlineData(EmailRecipientField.To, new string[0], "They go to the default address.")]
    [InlineData(EmailRecipientField.To, new[] { "ops@example.com" }, "They go to 1 own address.")]
    [InlineData(EmailRecipientField.Bcc, new[] { "ops@example.com", "dev@example.com" }, "They go to 2 own addresses in Bcc.")]
    [InlineData(EmailRecipientField.Bcc, new string[0], "They go to the default address in Bcc.")]
    public async Task DescribesRecipients_WithoutSignIn(EmailRecipientField field, string[] recipients, string expected)
    {
        // Act
        var page = await OpenAsync(field, recipients);

        // Assert
        Assert.Equal(expected, page.Find(".emails .recipients-default").TextContent);
        Assert.Empty(page.FindAll(".recipient-field"));
    }

    // [R]IGHT: A signed-in user sees the addresses. Without own recipients, the page names the default address.
    [Theory]
    [InlineData(new string[0], "They go to the default address admin@example.com.")]
    [InlineData(new[] { "ops@example.com" }, null)]
    public async Task ShowsAddresses_AfterSignIn(string[] recipients, string? expectedDefault)
    {
        // Arrange
        SignIn();

        // Act
        var page = await OpenAsync(sendEmails: true, recipients);

        // Assert
        Assert.Equal(recipients, Recipients(page));
        Assert.Equal(expectedDefault, page.FindAll(".recipients-default").SingleOrDefault()?.TextContent);
    }

    // [R]IGHT: The switch turns the emails off and on again. It saves at once, and the page shows it.
    [Fact]
    public async Task Switch_TurnsEmailsOffAndOn()
    {
        // Arrange
        SignIn();
        var page = await OpenAsync();

        // Act
        await ClickAsync(page, () => page.Find(".emails button[role=switch]"));
        page.WaitForAssertion(() => Assert.Equal("false", page.Find(".emails [role=switch]").GetAttribute("aria-checked")));
        var afterFirstClick = (Saved.SendEmails, await ReadAsync(page, ".emails .hint"));
        await ClickAsync(page, () => page.Find(".emails button[role=switch]"));

        // Assert
        Assert.Equal((false, "Turned off. Warden only writes the alerts of this pair to the log."), afterFirstClick);
        page.WaitForAssertion(() => Assert.True(Saved.SendEmails));
    }

    // [R]IGHT: Bcc hides the recipients from each other, and To shows them again. Each choice is saved at once, and the addresses stay.
    [Fact]
    public async Task ChoosesBcc_AndToAgain()
    {
        // Arrange
        SignIn();
        var page = await OpenAsync(EmailRecipientField.To, "ops@example.com", "dev@example.com");
        var before = (ChosenField(page), page.Find(".recipient-field + .hint").TextContent);

        // Act
        await ChooseAsync(page, "Bcc");
        page.WaitForAssertion(() => Assert.Equal("Bcc", ChosenField(page)));
        var afterBcc = (Saved.EmailRecipientField, await ReadAsync(page, ".recipient-field + .hint"));
        await ChooseAsync(page, "To");

        // Assert
        Assert.Equal(("To", "Every recipient sees the addresses of the others."), before);
        Assert.Equal((EmailRecipientField.Bcc, "No recipient sees the addresses of the others."), afterBcc);
        page.WaitForAssertion(() => Assert.Equal(EmailRecipientField.To, Saved.EmailRecipientField));
        Assert.Equal(["ops@example.com", "dev@example.com"], Saved.EmailRecipients);
        Assert.Equal(2, _store.Saves);
    }

    // [B]OUNDARY: A click on the choice that is already made changes nothing, so the log does not report a change
    [Fact]
    public async Task ClickOnChosenField_SavesNothing()
    {
        // Arrange
        SignIn();
        var page = await OpenAsync(EmailRecipientField.Bcc, "ops@example.com");

        // Act
        await ChooseAsync(page, "Bcc");

        // Assert
        Assert.Equal("Bcc", ChosenField(page));
        Assert.Equal(0, _store.Saves);
    }

    // [R]IGHT: Several addresses can be added at once, separated by commas or spaces. The field is emptied afterwards.
    [Fact]
    public async Task AddsSeveralAddresses_WithEnter()
    {
        // Arrange
        SignIn();
        var page = await OpenAsync(sendEmails: true, "ops@example.com");

        // Act
        Enter(page, "dev@example.com, qa@example.com  OPS@example.com");

        // Assert
        page.WaitForAssertion(() => Assert.Equal(["ops@example.com", "dev@example.com", "qa@example.com"], Recipients(page)));
        Assert.Equal(["ops@example.com", "dev@example.com", "qa@example.com"], Saved.EmailRecipients);
        Assert.Equal("", page.Find("#new-recipients").GetAttribute("value"));
    }

    // [R]IGHT: The button adds the address as well, and a click on the cross removes one
    [Fact]
    public async Task AddsWithButton_AndRemovesAddress()
    {
        // Arrange
        SignIn();
        var page = await OpenAsync(sendEmails: true, "ops@example.com");

        // Act
        page.Find("#new-recipients").Input("dev@example.com");
        await ClickAsync(page, () => page.FindAll(".add-recipient button").Single());
        page.WaitForAssertion(() => Assert.Equal(2, Recipients(page).Length));
        await ClickAsync(page, () => page.Find("[aria-label='Remove ops@example.com']"));

        // Assert
        page.WaitForAssertion(() => Assert.Equal(["dev@example.com"], Recipients(page)));
        Assert.Equal(["dev@example.com"], Saved.EmailRecipients);
    }

    // [E]RROR: An empty field, a known address and a wrong address change nothing and say why
    [Theory]
    [InlineData(" , ", "Enter an email address.")]
    [InlineData("OPS@example.com", "This address is already in the list.")]
    [InlineData("ops", "Pair 'Shop': EmailRecipients: 'ops' is not a valid email address.")]
    public async Task RejectsInput_AndSaysWhy(string text, string expectedError)
    {
        // Arrange
        SignIn();
        var page = await OpenAsync(sendEmails: true, "ops@example.com");

        // Act
        Enter(page, text);

        // Assert
        page.WaitForAssertion(() => Assert.Equal(expectedError, page.Find(".emails .errors").TextContent.Trim()));
        Assert.Equal(["ops@example.com"], Saved.EmailRecipients);
        Assert.Equal(0, _store.Saves);
    }

    // [E]RROR: The sign-in may have expired since the page was opened. Then nothing changes.
    [Fact]
    public async Task ChangesNothing_WhenSignInHasExpired()
    {
        // Arrange
        SignInWithExpiredSession();
        var page = await OpenAsync();

        // Act
        await ClickAsync(page, () => page.Find(".emails button[role=switch]"));

        // Assert
        page.WaitForAssertion(() => Assert.Equal("Your sign-in has expired. Sign in again to change the emails.", page.Find(".emails .errors").TextContent.Trim()));
        Assert.True(Saved.SendEmails);
    }
}

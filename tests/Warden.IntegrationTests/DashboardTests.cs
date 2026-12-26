using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Application.Security;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Monitoring.Targets;

namespace Warden.IntegrationTests;

/// <summary>
/// Tests the dashboard with real requests: the pages, the sign-in with its cookie, and the protection against forms of other websites.
/// The worker is removed, so nothing is monitored.
/// </summary>
public sealed partial class DashboardTests : IDisposable
{
    private const string Password = "correct horse battery";

    /// <summary>
    /// Created once, because a hash takes a moment on purpose.
    /// </summary>
    private static readonly string Hash = PasswordHash.Create(Password);

    private readonly string _folder = Directory.CreateTempSubdirectory("warden-test-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [GeneratedRegex("name=\"__RequestVerificationToken\" value=\"([^\"]+)\"")]
    private static partial Regex TokenPattern();

    [GeneratedRegex("<link rel=\"icon\" href=\"([^\"]+)\"")]
    private static partial Regex IconPattern();

    private WebApplicationFactory<Program> CreateFactory(Action<IWebHostBuilder>? configure = null)
        => new WardenApplicationFactory { DataFolder = _folder }.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Dashboard:Username", "admin");
            builder.UseSetting("Dashboard:PasswordHash", Hash);
            builder.ConfigureTestServices(services => services.Remove(services.Single(service => service.ImplementationType == typeof(Worker))));
            configure?.Invoke(builder);
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> factory)
        => factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    /// <summary>
    /// Fills in the form of the sign-in like a browser.
    /// </summary>
    private static async Task<HttpResponseMessage> SignInAsync(HttpClient client, string password, string returnUrl = "")
    {
        var page = await client.GetStringAsync("/login" + returnUrl);
        return await client.PostAsync("/login" + returnUrl, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login",
            ["__RequestVerificationToken"] = TokenPattern().Match(page).Groups[1].Value,
            ["Input.Username"] = "admin",
            ["Input.Password"] = password
        }));
    }

    // [R]IGHT: Warden delivers the dashboard itself. It shows the pairs already in the first answer, before the browser connects.
    [Fact]
    public async Task Get_ShowsPairs()
    {
        // Arrange
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        await factory.Services.GetRequiredService<PairCatalog>().AddAsync(new MonitorPairConfig
        {
            Name = "Shop",
            Main = new MonitorTargetConfig { Type = "Ping", HealthCheckUrl = "http://localhost" },
            Fallback = new MonitorTargetConfig { Type = "None" }
        }, "test");
        var machine = new PairStateMachine("Shop", new NoOpMonitor(), new NoOpMonitor());
        await machine.TickAsync(CancellationToken.None);
        factory.Services.GetRequiredService<PairManager>().Register("Shop", machine);

        // Act
        var page = await client.GetStringAsync("/");

        // Assert
        Assert.Contains(">Monitored pairs</h1>", page);
        Assert.Contains("<a href=\"pair?name=Shop\" class=\"card-link\">Shop</a>", page);
        Assert.Contains("_framework/blazor.web", page);
    }

    // [R]IGHT: The page of a pair shows its timeline and its emails. The addresses belong to people, so only a signed-in user sees them.
    [Fact]
    public async Task PairPage_ShowsAddresses_OnlyAfterSignIn()
    {
        // Arrange
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        await factory.Services.GetRequiredService<PairCatalog>().AddAsync(new MonitorPairConfig
        {
            Name = "Shop",
            Main = new MonitorTargetConfig { Type = "Ping", HealthCheckUrl = "http://localhost" },
            Fallback = new MonitorTargetConfig { Type = "None" },
            EmailRecipients = ["ops@example.com"]
        }, "test");

        // Act
        var anonymous = await client.GetStringAsync("/pair?name=Shop");
        await SignInAsync(client, Password);
        var signedIn = await client.GetStringAsync("/pair?name=Shop");

        // Assert
        Assert.Contains(">Timeline</h2>", anonymous);
        Assert.Contains("They go to 1 own address.", anonymous);
        Assert.DoesNotContain("ops@example.com", anonymous);
        Assert.Contains("<span>ops@example.com</span>", signedIn);
    }

    // [R]IGHT: The script of Blazor and the styles are delivered as well
    [Theory]
    [InlineData("/dashboard.css", "text/css")]
    [InlineData("/_framework/blazor.web.js", "text/javascript")]
    [InlineData("/favicon.ico", "image/x-icon")] // Some programs ask for it without reading the page
    public async Task Get_DeliversFiles(string path, string contentType)
    {
        // Arrange
        using var factory = CreateFactory();
        using var client = CreateClient(factory);

        // Act
        var response = await client.GetAsync(path);

        // Assert
        Assert.Equal((HttpStatusCode.OK, contentType), (response.StatusCode, response.Content.Headers.ContentType?.MediaType));
    }

    // [C]ROSS-CHECK: Every page names its icons, also the static sign-in, and Warden delivers them.
    // Without an icon, the browser asks for /favicon.ico anyway and reports the 404 in its console.
    [Theory]
    [InlineData("/")]
    [InlineData("/login")]
    public async Task Page_NamesIcons_ThatAreDelivered(string page)
    {
        // Arrange
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        var html = await client.GetStringAsync(page);

        // Act
        var types = new List<string?>();
        foreach (Match link in IconPattern().Matches(html))
        {
            var response = await client.GetAsync("/" + link.Groups[1].Value);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            types.Add(response.Content.Headers.ContentType?.MediaType);
        }

        // Assert
        Assert.Equal(["image/x-icon", "image/svg+xml"], types);
    }

    // [R]IGHT: Behind a reverse proxy with HTTPS on the same computer, redirects lead to the address of the proxy, and the cookie is only
    // sent over HTTPS. A proxy on another computer is not trusted, so nobody can pretend to use HTTPS or another address.
    [Theory]
    [InlineData("127.0.0.1", "https://warden.example/login?ReturnUrl=%2Fadd")]
    [InlineData("10.0.0.5", "http://localhost/login?ReturnUrl=%2Fadd")]
    public async Task Redirect_UsesHeadersOfProxy_OnlyFromSameComputer(string proxy, string expectedLocation)
    {
        // Arrange
        using var factory = CreateFactory();

        // Act
        var context = await factory.Server.SendAsync(request =>
        {
            request.Request.Method = "GET";
            request.Request.Path = "/add";
            request.Request.Headers["X-Forwarded-Proto"] = "https";
            request.Request.Headers["X-Forwarded-Host"] = "warden.example";
            request.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
            request.Connection.RemoteIpAddress = IPAddress.Parse(proxy);
        });

        // Assert
        Assert.Equal((302, expectedLocation), (context.Response.StatusCode, context.Response.Headers.Location.ToString()));
    }

    // [C]ROSS-CHECK: scripts/warden.ps1 reads this mark to find out whether it has to ask for a login
    [Theory]
    [InlineData(true, "data-login=\"ready\"")]
    [InlineData(false, "data-login=\"missing\"")]
    public async Task LoginPage_ShowsWhetherLoginIsSetUp(bool hasLogin, string expectedMark)
    {
        // Arrange
        using var factory = CreateFactory(builder =>
        {
            if (!hasLogin)
            {
                builder.UseSetting("Dashboard:Username", "");
                builder.UseSetting("Dashboard:PasswordHash", "");
            }
        });
        using var client = CreateClient(factory);

        // Act
        var page = await client.GetStringAsync("/login");

        // Assert
        Assert.Contains(expectedMark, page);
    }

    // [E]RROR: Without a sign-in, the page to add pairs leads to the sign-in
    [Fact]
    public async Task GetAddPage_LeadsToSignIn_WithoutSignIn()
    {
        // Arrange
        using var factory = CreateFactory();
        using var client = CreateClient(factory);

        // Act
        var response = await client.GetAsync("/add");

        // Assert
        Assert.Equal((HttpStatusCode.Redirect, "http://localhost/login?ReturnUrl=%2Fadd"), (response.StatusCode, response.Headers.Location?.ToString()));
    }

    // [R]IGHT: The right password signs in with a cookie that scripts cannot read and other websites cannot use.
    // Afterwards, the page that needed the sign-in opens.
    [Fact]
    public async Task SignIn_WithRightPassword_OpensPageToAddPairs()
    {
        // Arrange
        using var factory = CreateFactory();
        using var client = CreateClient(factory);

        // Act
        var response = await SignInAsync(client, Password, "?ReturnUrl=%2Fadd");
        var addPage = await client.GetAsync("/add");

        // Assert
        Assert.Equal((HttpStatusCode.Redirect, "http://localhost/add"), (response.StatusCode, response.Headers.Location?.ToString()));
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"), value => value.StartsWith("Warden.Dashboard=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie);
        Assert.Contains("samesite=strict", cookie);
        Assert.Equal(HttpStatusCode.OK, addPage.StatusCode);
        Assert.Contains("Add a pair", await addPage.Content.ReadAsStringAsync());
    }

    // [E]RROR: A wrong password is rejected without a cookie
    [Fact]
    public async Task SignIn_WithWrongPassword_ShowsError()
    {
        // Arrange
        using var factory = CreateFactory();
        using var client = CreateClient(factory);

        // Act
        var response = await SignInAsync(client, "wrong password!");

        // Assert
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("The username or the password is wrong.", await response.Content.ReadAsStringAsync());
        Assert.False(response.Headers.Contains("Set-Cookie") && response.Headers.GetValues("Set-Cookie").Any(value => value.StartsWith("Warden.Dashboard=", StringComparison.Ordinal)));
    }

    // [E]RROR: A form of another website cannot sign in, because it does not know the token of the page
    [Fact]
    public async Task SignIn_WithoutToken_IsRejected()
    {
        // Arrange
        using var factory = CreateFactory();
        using var client = CreateClient(factory);

        // Act
        var response = await client.PostAsync("/login", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["_handler"] = "login",
            ["Input.Username"] = "admin",
            ["Input.Password"] = Password
        }));

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // [R]IGHT: Signing out ends the sign-in. Another website cannot sign the user out, because it does not know the token.
    [Fact]
    public async Task SignOut_EndsSignIn_OnlyWithToken()
    {
        // Arrange
        using var factory = CreateFactory();
        using var client = CreateClient(factory);
        await SignInAsync(client, Password);
        var page = await client.GetStringAsync("/");

        // Act
        var withoutToken = await client.PostAsync("/logout", new FormUrlEncodedContent([]));
        var withToken = await client.PostAsync("/logout", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = TokenPattern().Match(page).Groups[1].Value
        }));
        var addPage = await client.GetAsync("/add");

        // Assert
        Assert.Equal(HttpStatusCode.BadRequest, withoutToken.StatusCode);
        Assert.Equal((HttpStatusCode.Redirect, "/"), (withToken.StatusCode, withToken.Headers.Location?.OriginalString));
        Assert.Equal(HttpStatusCode.Redirect, addPage.StatusCode);
    }

    // [R]IGHT: The title in the head is interactive like the pages that set it. Otherwise Blazor writes a warning with every page view,
    // and the title cannot change while the page is open. Only the sign-in is static, because only a normal request can set its cookie.
    [Fact]
    public async Task Pages_AreInteractiveWithTheirTitle_WithoutWarnings()
    {
        // Arrange
        var log = new WarningLog();
        using var factory = CreateFactory(builder => builder.ConfigureServices(services => services.AddSingleton<ILoggerProvider>(log)));
        using var client = CreateClient(factory);
        await factory.Services.GetRequiredService<PairCatalog>().AddAsync(new MonitorPairConfig
        {
            Name = "Shop",
            Main = new MonitorTargetConfig { Type = "Ping", HealthCheckUrl = "http://localhost" },
            Fallback = new MonitorTargetConfig { Type = "None" }
        }, "test");
        await SignInAsync(client, Password);

        // Act
        var heads = new Dictionary<string, string>();
        foreach (var page in new[] { "/", "/pair?name=Shop", "/add", "/login" })
        {
            var html = await client.GetStringAsync(page);
            heads[page] = html[..html.IndexOf("</head>", StringComparison.Ordinal)];
        }

        // Assert
        Assert.DoesNotContain(log.Entries, entry => entry.Category.StartsWith("Microsoft.AspNetCore.Components", StringComparison.Ordinal));
        Assert.All(new[] { "/", "/pair?name=Shop", "/add" }, page => Assert.Contains("<!--Blazor:{\"type\":\"server\"", heads[page]));
        Assert.DoesNotContain("<!--Blazor:", heads["/login"]);
        Assert.Contains("<title>Shop · Warden</title>", heads["/pair?name=Shop"]);
    }

    // [E]RROR: Half a login or the password itself in the settings is a mistake, so Warden does not start
    [Theory]
    [InlineData("Dashboard:PasswordHash", "", "Dashboard: Username and PasswordHash must either both be set or both be empty.")]
    [InlineData("Dashboard:PasswordHash", Password, "Dashboard: PasswordHash is not valid.")]
    public void Host_DoesNotStart_WithWrongLogin(string key, string value, string expectedMessage)
    {
        // Act
        var error = Record.Exception(() =>
        {
            using var factory = CreateFactory(builder => builder.UseSetting(key, value));
            factory.CreateClient().Dispose();
        });

        // Assert
        Assert.Contains(expectedMessage, Assert.IsType<OptionsValidationException>(error).Message);
    }

    // [R]IGHT: A pair that was added in the dashboard is saved, so it is still there after a restart
    [Fact]
    public async Task AddedPair_IsKept_AfterRestart()
    {
        // Arrange
        using (var factory = CreateFactory())
        {
            await factory.Services.GetRequiredService<PairCatalog>().AddAsync(new MonitorPairConfig
            {
                Name = "Shop",
                Main = new MonitorTargetConfig { Type = "Ping", HealthCheckUrl = "http://localhost" },
                Fallback = new MonitorTargetConfig { Type = "None" }
            }, "test");
        }

        // Act
        using var restarted = CreateFactory();

        // Assert
        Assert.Equal(["Shop"], restarted.Services.GetRequiredService<PairCatalog>().Pairs.Select(pair => pair.Name));
        Assert.True(File.Exists(Path.Combine(_folder, "pairs.json")));
    }
}

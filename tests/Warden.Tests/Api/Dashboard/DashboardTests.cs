using System.Security.Claims;
using AngleSharp.Dom;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Warden.Api.Dashboard;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;
using Warden.Application.Storage;
using Warden.Domain.Monitoring;
using Warden.Domain.StateMachine;
using Warden.Infrastructure.Monitoring.Targets;
using Warden.Tests.TestDoubles;

namespace Warden.Tests.Api.Dashboard;

/// <summary>
/// Base class for tests of the dashboard. The pairs are not monitored. A test registers their state machines itself.
/// The pages render like in an interactive dashboard, so they update themselves.
/// </summary>
public abstract class DashboardTests : BunitContext
{
    protected readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 3, 12, 0, 0, TimeSpan.Zero));
    protected readonly PairManager _pairManager = new();
    protected readonly StatusFeed _feed = new();
    protected readonly FakePairMonitoring _monitoring = new();
    protected readonly FakePairStore _store = new();
    protected readonly PairHistory _history = new(new FakeHistoryStore(), NullLogger<PairHistory>.Instance);
    protected readonly TestOptionsMonitor<DashboardSettings> _settings = new(new DashboardSettings { Username = "admin", PasswordHash = DashboardLoginTests.Hash });
    protected readonly FakeHealthCheckService _healthChecks = new();
    protected readonly DashboardLogin _login;
    private readonly BunitAuthorizationContext _authorization;

    protected DashboardTests()
    {
        _login = new DashboardLogin(_settings, NullLogger<DashboardLogin>.Instance, _time);
        Services.AddSingleton<TimeProvider>(_time);
        Services.AddSingleton(Options.Create(new MonitorSettings { Smtp = new SmtpSettings { ToEmail = "admin@example.com" } }));
        Services.AddSingleton(_pairManager);
        Services.AddSingleton(_feed);
        Services.AddSingleton(_history);
        Services.AddSingleton(_login);
        Services.AddSingleton<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService>(_healthChecks);
        Services.AddSingleton(_ => Catalog); // Created later by the test
        Services.AddDashboardViewModels();
        _authorization = AddAuthorization();
        SetRendererInfo(new RendererInfo("Server", isInteractive: true));
    }

    protected PairCatalog Catalog { get; private set; } = default!;

    protected NavigationManager Navigation => Services.GetRequiredService<NavigationManager>();

    /// <summary>
    /// Has to be called before the first page is rendered.
    /// </summary>
    protected async Task UsePairsAsync(params MonitorPairConfig[] pairs)
    {
        Catalog = await TestPairs.CreateCatalogAsync(pairs, _monitoring, _feed, _store);
    }

    /// <summary>
    /// Monitors the pair once, so it has a state.
    /// </summary>
    protected async Task<PairStateMachine> CheckAsync(string name, HealthStatus mainStatus = HealthStatus.Running)
    {
        var machine = new PairStateMachine(name, new FakeMonitorTarget(mainStatus), new NoOpMonitor(), PairPolicy.Default, _time);
        await machine.TickAsync(CancellationToken.None);
        _pairManager.Register(name, machine);
        return machine;
    }

    /// <summary>
    /// Signs in like the sign-in page.
    /// </summary>
    protected void SignIn()
    {
        var user = _login.SignIn("admin", "correct horse battery", "10.0.0.1").User!;
        _authorization.SetAuthorized("admin");
        _authorization.SetClaims([.. user.Claims.Where(claim => claim.Type != ClaimTypes.Name)]);
    }

    /// <summary>
    /// The page shows the buttons of a signed-in user, but the sign-in has expired in the meantime.
    /// </summary>
    protected void SignInWithExpiredSession() => _authorization.SetAuthorized("admin");

    /// <summary>
    /// Clicks an element of a page that updates itself. If the page did this between finding the element and the click, it would
    /// already have replaced the element. Therefore, both steps run together on the dispatcher of the page.
    /// </summary>
    protected static Task ClickAsync<TPage>(IRenderedComponent<TPage> page, Func<IElement> findElement) where TPage : IComponent
        => page.InvokeAsync(() => findElement().Click());

    /// <summary>
    /// Returns the text of an element between two clicks. If a page that updates itself was read outside of its dispatcher at the
    /// same time, bUnit could keep the old elements, and the next click would not find its handler.
    /// </summary>
    protected static Task<string> ReadAsync<TPage>(IRenderedComponent<TPage> page, string selector) where TPage : IComponent
        => page.InvokeAsync(() => page.Find(selector).TextContent);
}

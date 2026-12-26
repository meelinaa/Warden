using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Options;

namespace Warden.Api.Dashboard;

/// <summary>
/// Adds the dashboard to Warden. Everyone who can open it can see the pairs, like with the API. Only a signed-in user can add and remove them.
/// </summary>
public static class DashboardSetup
{
    /// <summary>
    /// The name of the cookie of a sign-in.
    /// </summary>
    public const string CookieName = "Warden.Dashboard";

    public static void AddDashboard(this WebApplicationBuilder builder)
    {
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();

        builder.Services.AddSingleton<IValidateOptions<DashboardSettings>, DashboardSettingsValidator>();
        builder.Services.AddOptions<DashboardSettings>()
            .Bind(builder.Configuration.GetSection("Dashboard"), options => options.ErrorOnUnknownConfiguration = true)
            .ValidateOnStart();
        builder.Services.AddSingleton<DashboardLogin>();
        builder.Services.AddDashboardViewModels();

        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddScoped<AuthenticationStateProvider, DashboardAuthenticationStateProvider>();
        builder.Services.AddAuthorization();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
        {
            options.Cookie.Name = CookieName;
            options.Cookie.HttpOnly = true; // Scripts cannot read it.
            options.Cookie.SameSite = SameSiteMode.Strict; // Other websites cannot use it, also not for the connection of the dashboard.
            options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest; // Only sent over HTTPS, if the dashboard is used with HTTPS
            options.ExpireTimeSpan = DashboardLogin.SessionLength;
            options.SlidingExpiration = false;
            options.LoginPath = "/login";
            options.AccessDeniedPath = "/login";
            options.Events.OnValidatePrincipal = async context =>
            {
                // The sign-in ends at once if the login has been changed in the settings.
                if (!context.HttpContext.RequestServices.GetRequiredService<DashboardLogin>().IsValid(context.Principal!))
                {
                    context.RejectPrincipal();
                    await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                }
            };
        });
    }

    /// <summary>
    /// Adds the view models. Every component gets its own one, so two open pages do not influence each other.
    /// </summary>
    public static void AddDashboardViewModels(this IServiceCollection services)
    {
        services.AddTransient<AddPairViewModel>();
        services.AddTransient<EmailAlertsViewModel>();
        services.AddTransient<PairPageViewModel>();
        services.AddTransient<TimelineViewModel>();
    }

    /// <summary>
    /// Has to be called before the endpoints of the API are mapped.
    /// </summary>
    public static void UseDashboard(this WebApplication app)
    {
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseAntiforgery(); // Forms of other websites cannot sign in.

        app.MapStaticAssets();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

        // The middleware only checks the token. Without form parameters, the endpoint itself has to reject a request without it.
        app.MapPost("/logout", async (HttpContext context, IAntiforgery antiforgery) =>
        {
            if (!await antiforgery.IsRequestValidAsync(context))
                return Results.BadRequest();

            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.LocalRedirect("~/");
        });
    }
}

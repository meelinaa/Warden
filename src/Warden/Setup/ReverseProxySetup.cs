using Microsoft.AspNetCore.HttpOverrides;

namespace Warden.Setup;

/// <summary>
/// Lets Warden run behind a reverse proxy.
/// </summary>
public static class ReverseProxySetup
{
    /// <summary>
    /// Has to be called first, so everything after it sees the address of the browser.
    /// </summary>
    public static void UseReverseProxy(this WebApplication app)
    {
        // Behind a reverse proxy with HTTPS on the same computer, like the README recommends, the address and the protocol of the browser count.
        // Only then is the cookie of the dashboard sent over HTTPS alone, and redirects lead to the right address. Proxies on other computers
        // are not trusted, so nobody can pretend to use HTTPS or another address.
        app.UseForwardedHeaders(new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost
        });
    }
}

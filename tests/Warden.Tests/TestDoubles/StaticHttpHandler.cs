using System.Net;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Answers every request with the same status code and remembers the requested URLs.
/// </summary>
public sealed class StaticHttpHandler(HttpStatusCode statusCode) : HttpMessageHandler
{
    public HttpStatusCode StatusCode { get; set; } = statusCode;

    public HttpContent? Content { get; init; }

    public List<string> RequestedUrls { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        RequestedUrls.Add(request.RequestUri!.OriginalString);
        return Task.FromResult(new HttpResponseMessage(StatusCode) { Content = Content });
    }
}

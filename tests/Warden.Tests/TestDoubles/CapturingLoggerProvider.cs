using Microsoft.Extensions.Logging;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Log target that keeps all entries of all categories.
/// </summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public CapturingLogger<CapturingLoggerProvider> Logger { get; } = new();

    public ILogger CreateLogger(string categoryName) => Logger;

    public void Dispose()
    {
    }
}

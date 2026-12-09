using Microsoft.Extensions.Options;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Settings that a test can change, like a changed appsettings.json.
/// </summary>
public sealed class TestOptionsMonitor<T>(T value) : IOptionsMonitor<T>
{
    public T Value { get; set; } = value;

    /// <summary>
    /// If set, reading the settings fails, like after an invalid change.
    /// </summary>
    public Exception? Error { get; set; }

    public T CurrentValue => Error is null ? Value : throw Error;

    public T Get(string? name) => CurrentValue;

    public IDisposable? OnChange(Action<T, string?> listener) => null;
}

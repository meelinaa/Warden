using Warden.Application.Notifications;

namespace Warden.Tests.TestDoubles;

/// <summary>
/// Keeps the unsent emails of a pair in memory.
/// </summary>
public sealed class FakeEmailOutbox : IEmailOutbox
{
    private IReadOnlyList<UnsentEmail> _unsentEmails = [];

    /// <summary>
    /// The unsent emails after the last update.
    /// </summary>
    public IReadOnlyList<UnsentEmail> UnsentEmails => Volatile.Read(ref _unsentEmails);

    /// <summary>
    /// Is called after every update.
    /// </summary>
    public Action? OnUpdate { get; set; }

    /// <summary>
    /// Saves the emails. By default, this always works at once.
    /// </summary>
    public Func<Task> OnSave { get; set; } = () => Task.CompletedTask;

    public void Update(string pairName, IReadOnlyList<UnsentEmail> unsentEmails)
    {
        Volatile.Write(ref _unsentEmails, unsentEmails);
        OnUpdate?.Invoke();
    }

    public Task SaveBeforeSendingAsync() => OnSave();
}

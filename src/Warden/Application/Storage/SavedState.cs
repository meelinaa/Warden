using Warden.Application.Notifications;
using Warden.Domain.StateMachine;

namespace Warden.Application.Storage;

/// <summary>
/// What Warden needs to continue after a restart.
/// </summary>
/// <param name="SavedAt">Until this time, Warden was certainly running.</param>
/// <param name="Pairs">The state of every pair by its name.</param>
public sealed record SavedState(DateTimeOffset SavedAt, IReadOnlyDictionary<string, SavedPair> Pairs);

/// <param name="Checkpoint">Null if nothing is known about the pair yet.</param>
public sealed record SavedPair(PairCheckpoint? Checkpoint, IReadOnlyList<UnsentEmail> UnsentEmails);

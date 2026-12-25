using Warden.Application.Notifications;
using Warden.Domain.StateMachine;

namespace Warden.Application.Storage;

/// <param name="Checkpoint">Null if nothing is known about the pair yet.</param>
public sealed record SavedPair(PairCheckpoint? Checkpoint, IReadOnlyList<UnsentEmail> UnsentEmails);

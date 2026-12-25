using Microsoft.AspNetCore.Components.Authorization;
using Warden.Application.Monitoring;
using Warden.Application.Storage;

namespace Warden.Api.Dashboard;

/// <summary>
/// Finds a pair with its history and removes it. Before that, the user has to confirm it.
/// </summary>
public sealed class PairPageViewModel(PairCatalog catalog, PairManager pairManager, PairHistory history,
    AuthenticationStateProvider authentication, DashboardLogin login)
{
    /// <summary>
    /// True while the page asks whether the pair should really be removed.
    /// </summary>
    public bool IsConfirming { get; private set; }

    /// <summary>
    /// The name of the pair that was removed on this page, or null.
    /// </summary>
    public string? RemovedPair { get; private set; }

    public IReadOnlyList<string> Errors { get; private set; } = [];

    /// <summary>
    /// Returns the current status of the pair, or null if there is no pair with this name.
    /// </summary>
    public PairView? Find(string? name) => name is null ? null : PairView.Find(name, catalog, pairManager);

    /// <summary>
    /// Returns the changes of the state, beginning with the newest one.
    /// </summary>
    public IReadOnlyList<HistoryEntry> GetChanges(string name) => history.GetNewest(name);

    public void AskToRemove() => IsConfirming = true;

    public void CancelRemoval() => IsConfirming = false;

    public async Task RemoveAsync(string name)
    {
        IsConfirming = false;
        if (await SignedInUser.GetAsync(authentication, login) is not { } user)
        {
            Errors = ["Your sign-in has expired. Sign in again to remove the pair."];
            return;
        }

        Errors = await catalog.RemoveAsync(name, user);
        if (Errors.Count == 0)
            RemovedPair = name;
    }
}

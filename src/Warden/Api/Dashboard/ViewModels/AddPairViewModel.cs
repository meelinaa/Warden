using Microsoft.AspNetCore.Components.Authorization;
using Warden.Application.Configuration;
using Warden.Application.Monitoring;

namespace Warden.Api.Dashboard;

/// <summary>
/// Adds a new pair from what was entered in the form.
/// </summary>
public sealed class AddPairViewModel(PairCatalog catalog, AuthenticationStateProvider authentication, DashboardLogin login)
{
    public PairInput Input { get; } = new();

    public IReadOnlyList<string> Errors { get; private set; } = [];

    public bool IsSaving { get; private set; }

    /// <returns>The name of the new pair, or null if it was not added. Then, the errors say why.</returns>
    public async Task<string?> AddAsync()
    {
        if (string.IsNullOrWhiteSpace(Input.Name))
        {
            Errors = ["Enter a name for the pair."];
            return null;
        }

        if (await SignedInUser.GetAsync(authentication, login) is not { } user)
        {
            Errors = ["Your sign-in has expired. Sign in again to add the pair."];
            return null;
        }

        IsSaving = true;
        MonitorPairConfig pair = Input.ToConfig();
        Errors = await catalog.AddAsync(pair, user);
        IsSaving = false;

        return Errors.Count == 0 ? pair.Name : null;
    }
}

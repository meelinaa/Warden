using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;
using Warden.Api.Contracts;
using Warden.Application.Monitoring;
using Warden.Application.Storage;
using Warden.Domain.StateMachine;

namespace Warden.Api.Controllers;

/// <summary>
/// API controller that exposes the real-time status and the history of all monitored service pairs.
/// Enables external dashboards and tooling to query pair health without additional pings.
/// </summary>
[ApiController]
[Route("api/v1/pairs")]
[Produces("application/json")]
public class StatusController(PairManager pairManager, PairHistory history) : ControllerBase
{
    /// <summary>
    /// Returns the current health status of all configured monitor pairs.
    /// </summary>
    /// <returns>A list of all pairs with their current state and last known health values.</returns>
    [HttpGet]
    [ProducesResponseType(typeof(IEnumerable<PairStatusDto>), StatusCodes.Status200OK)]
    public ActionResult<IEnumerable<PairStatusDto>> GetAll()
    {
        return Ok(pairManager.GetAll().Select(ToDto));
    }

    /// <summary>
    /// Returns the current health status of a single monitor pair by name.
    /// </summary>
    /// <param name="name">The unique name of the monitor pair as configured in appsettings.json.</param>
    /// <returns>The pair status, or 404 if no pair with that name exists.</returns>
    [HttpGet("{name}")]
    [ProducesResponseType(typeof(PairStatusDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<PairStatusDto> GetByName(string name)
    {
        PairStateMachine? machine = pairManager.Get(name);

        if (machine is null)
            return NotFound($"No monitor pair with name '{name}' found.");

        return Ok(ToDto(machine));
    }

    /// <summary>
    /// Returns the last changes of a pair's state, beginning with the newest one. They are kept after a restart of Warden.
    /// </summary>
    /// <param name="name">The unique name of the monitor pair as configured in appsettings.json.</param>
    /// <param name="limit">How many changes are returned at most.</param>
    /// <returns>The changes with their time and reason, or 404 if no pair with that name exists.</returns>
    [HttpGet("{name}/history")]
    [ProducesResponseType(typeof(IEnumerable<StateChangeDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ValidationProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public ActionResult<IEnumerable<StateChangeDto>> GetHistory(string name, [Range(1, PairHistory.MaxEntries)] int limit = 100)
    {
        if (pairManager.Get(name) is null)
            return NotFound($"No monitor pair with name '{name}' found.");

        return Ok(history.GetNewest(name, limit).Select(entry => new StateChangeDto(entry.Time, entry.From.ToString(), entry.To.ToString(), entry.Reason)));
    }

    private static PairStatusDto ToDto(PairStateMachine machine)
    {
        PairSnapshot snapshot = machine.Snapshot; // Only read once, so all values belong together.

        return new PairStatusDto(
            machine.Name,
            snapshot.State.ToString(),
            snapshot.StateChangedAt,
            snapshot.MainHealth?.ToString(),
            snapshot.FallbackHealth?.ToString(),
            snapshot.LastCheckedAt
        );
    }
}

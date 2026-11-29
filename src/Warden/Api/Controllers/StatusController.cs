using Microsoft.AspNetCore.Mvc;
using Warden.Api.Contracts;
using Warden.Application.Monitoring;
using Warden.Domain.StateMachine;

namespace Warden.Api.Controllers;

/// <summary>
/// API controller that exposes the real-time status of all monitored service pairs.
/// Enables external dashboards and tooling to query pair health without additional pings.
/// </summary>
[ApiController]
[Route("api/v1/pairs")]
[Produces("application/json")]
public class StatusController(PairManager pairManager) : ControllerBase
{
    /// <summary>
    /// Returns the current health status of all configured monitor pairs.
    /// </summary>
    /// <returns>A list of all pairs with their current state and last known health values.</returns>
    [HttpGet]
    [ProducesResponseType(typeof(IEnumerable<PairStatusDto>), StatusCodes.Status200OK)]
    public ActionResult<IEnumerable<PairStatusDto>> GetAll()
    {
        IEnumerable<PairStatusDto> result = pairManager
            .GetAll()
            .Select(m => new PairStatusDto(
                m.Name,
                m.CurrentState.ToString(),
                m.LastMainHealth?.ToString(),
                m.LastFallbackHealth?.ToString()
            ));

        return Ok(result);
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

        return Ok(new PairStatusDto(
            machine.Name,
            machine.CurrentState.ToString(),
            machine.LastMainHealth?.ToString(),
            machine.LastFallbackHealth?.ToString()
        ));
    }
}

using Microsoft.AspNetCore.Mvc;
using Warden.StateMachine;

namespace Warden.Controllers;

/// <summary>
/// API controller that provides endpoints to retrieve the current status of the monitored services.
/// It enables external dashboards or systems to view real-time health data.
/// </summary>
[ApiController]
[Route("api/v1")]
public class StatusController(PairManager pairManager) : ControllerBase
{
    /// <summary>
    /// Retrieves the current health state of all configured monitor pairs from the manager.
    /// This provides real-time live status (including PairState) without the delay of additional pings.
    /// </summary>
    [HttpGet("all")]
    public IActionResult GetStatus()
    {
        IEnumerable<PairStateMachine> machines = pairManager.GetAll();
        var result = machines.Select(m => new
        {
            PairName = m.Name,
            State = m.CurrentState.ToString(),
            LastMainHealth = m.LastMainHealth.ToString(),
            LastFallbackHealth = m.LastFallbackHealth.ToString()
        });

        return Ok(result);
    }
}

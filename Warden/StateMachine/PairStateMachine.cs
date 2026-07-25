using Stateless;
using Warden.Enums;
using Warden.Monitoring;

namespace Warden.StateMachine
{
    /// <summary>
    /// Represents the state machine that manages the lifecycle of a main and fallback monitor target pair.
    /// It handles health checks, failovers, and recovery processes.
    /// </summary>
    public class PairStateMachine
    {
        private readonly StateMachine<PairState, PairTrigger> _machine;
        private readonly IMonitorTarget _mainTarget;
        private readonly IMonitorTarget _fallbackTarget;

        public string Name { get; }
        public PairState CurrentState => _machine.State;
        public HealthStatus? LastMainHealth { get; private set; }
        public HealthStatus? LastFallbackHealth { get; private set; }

        public event Func<PairStateMachine, string, Task>? OnMainServiceCrashedAsync;
        public event Func<PairStateMachine, string, Task>? OnMainServiceRecoveredAsync;

        /// <summary>
        /// Raised when an internal operation (e.g. StopAsync on the main target) fails.
        /// Allows the caller to react to partial failures without the state machine needing a logger.
        /// </summary>
        public event Func<PairStateMachine, string, Task>? OnOperationFailedAsync;

        /// <summary>
        /// Initializes a new instance of the PairStateMachine class and configures its state transitions.
        /// </summary>
        public PairStateMachine(string name, IMonitorTarget mainTarget, IMonitorTarget fallbackTarget)
        {
            Name = name;
            _mainTarget = mainTarget;
            _fallbackTarget = fallbackTarget;

            _machine = new StateMachine<PairState, PairTrigger>(PairState.Startup);

            // 1. Startup: Clean entry point. 
            // The worker fires "Initialized" to officially start monitoring.
            _machine.Configure(PairState.Startup)
                .Permit(PairTrigger.Initialized, PairState.Healthy);

            // 2. Healthy: The normal state. Main service is running, everything is fine.
            // As soon as an error is detected (Crashed or Stopped), immediately switch to fallback.
            _machine.Configure(PairState.Healthy)
                .OnEntryFromAsync(PairTrigger.HealthCheckOk, async () => 
                {
                    // Called when transition back to Healthy from Recovering.
                    //await _emailNotifier.SendAlertAsync(Name, "SERVICE RECOVERED", $"The main service for {Name} has recovered and normal operation resumed.");
                    if (OnMainServiceRecoveredAsync != null)
                    {
                        await OnMainServiceRecoveredAsync.Invoke(this, $"The main service for {Name} has recovered.");
                    }
                })
                .Permit(PairTrigger.HealthCheckFailed, PairState.FallbackActive)
                .Permit(PairTrigger.MainCrashed, PairState.FallbackActive);

            // 3. FallbackActive: The main service has an issue.
            // On entry, the defective main service is stopped and the fallback is spun up.
            _machine.Configure(PairState.FallbackActive)
                .OnEntryAsync(async () =>
                {
                    if (OnMainServiceCrashedAsync != null)
                    {
                        await OnMainServiceCrashedAsync.Invoke(this, $"The main service for {Name} failed. Activating fallback.");
                    }

                    // StopAsync des Main-Targets kann fehlschlagen (z.B. Container bereits weg).
                    // Wir loggen den Fehler, blockieren aber den Start des Fallbacks nicht –
                    // die State Machine ist bereits in FallbackActive und muss konsistent bleiben.
                    try
                    {
                        await _mainTarget.StopAsync();
                    }
                    catch (Exception ex)
                    {
                        if (OnOperationFailedAsync != null)
                            await OnOperationFailedAsync.Invoke(this, $"Failed to stop main target for '{Name}': {ex.Message}");
                    }

                    // Fallback starten ist kritisch – schlägt das fehl, propagiert die Exception
                    // zum Worker, der sie loggt. Der State bleibt FallbackActive, was korrekt ist.
                    await _fallbackTarget.StartAsync();
                })
                // As soon as the main service reports OK again, initiate recovery.
                .Permit(PairTrigger.HealthCheckOk, PairState.Recovering);

            // 4. Recovering: The transitional phase. The main service is reporting back.
            // Start the main service (if not already done) and wait to see if it remains stable.
            _machine.Configure(PairState.Recovering)
                .OnEntryAsync(async () =>
                {
                    await _mainTarget.StartAsync();
                })
                // If it remains stable after starting (next tick reports Running), go back to Healthy.
                .Permit(PairTrigger.HealthCheckOk, PairState.Healthy)
                // If it crashes again immediately, abort recovery and return to Fallback.
                .Permit(PairTrigger.HealthCheckFailed, PairState.FallbackActive)
                .Permit(PairTrigger.MainCrashed, PairState.FallbackActive)
                // Once leave this state towards Healthy, can safely shut down the fallback.
                .OnExitAsync(async () => 
                {
                    if (_machine.State == PairState.Healthy) // Only stop if it really goes to Healthy!
                    {
                        await _fallbackTarget.StopAsync();
                    }
                });
        }

        /// <summary>
        /// Asynchronously fires a trigger to the state machine.
        /// </summary>
        internal async Task FireAsync(PairTrigger trigger)
        {
            await _machine.FireAsync(trigger);
        }

        /// <summary>
        /// Performs a single monitoring tick. Checks health of both targets and triggers state transitions based on results.
        /// </summary>
        public async Task TickAsync(CancellationToken ct)
        {
            HealthStatus status = await _mainTarget.CheckHealthAsync(ct);
            LastMainHealth = status;

            HealthStatus fallbackStatus = await _fallbackTarget.CheckHealthAsync(ct);
            LastFallbackHealth = fallbackStatus;

            switch (status)
            {
                case HealthStatus.Running:
                    if (_machine.CanFire(PairTrigger.HealthCheckOk))
                        await _machine.FireAsync(PairTrigger.HealthCheckOk);
                    break;

                case HealthStatus.Stopped:
                case HealthStatus.Paused:
                    if (_machine.CanFire(PairTrigger.HealthCheckFailed))
                        await _machine.FireAsync(PairTrigger.HealthCheckFailed);
                    break;

                case HealthStatus.Crashed:
                    if (_machine.CanFire(PairTrigger.MainCrashed))
                        await _machine.FireAsync(PairTrigger.MainCrashed);
                    break;               
            }
        }
    }
}

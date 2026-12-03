using Warden.Domain.StateMachine;

namespace Warden.Tests.TestDoubles;

public static class PairStateMachineExtensions
{
    extension(PairStateMachine machine)
    {
        /// <summary>
        /// Calls the handler for every event of this kind.
        /// </summary>
        public void On<TEvent>(Func<TEvent, Task> handler) where TEvent : PairEvent
            => machine.OnEventAsync += pairEvent => pairEvent is TEvent expected ? handler(expected) : Task.CompletedTask;

        /// <inheritdoc cref="On{TEvent}(PairStateMachine, Func{TEvent, Task})"/>
        public void On<TEvent>(Action<TEvent> handler) where TEvent : PairEvent
            => machine.On<TEvent>(pairEvent =>
            {
                handler(pairEvent);
                return Task.CompletedTask;
            });
    }
}

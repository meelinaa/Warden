using Microsoft.AspNetCore.Components;
using Warden.Application.Monitoring;

namespace Warden.Api.Dashboard;

/// <summary>
/// A part of the dashboard that updates itself as soon as something changes, and at least every second, so times like "3 s ago"
/// stay current. Before the page is interactive, it is rendered once. It never slows down the monitoring, because it only waits for changes.
/// </summary>
public abstract class LiveComponent : ComponentBase, IDisposable
{
    private static readonly TimeSpan MaxPause = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Many pairs can change at almost the same time. Their changes are shown together.
    /// </summary>
    private static readonly TimeSpan MinPause = TimeSpan.FromMilliseconds(100);

    private readonly CancellationTokenSource _disposed = new();

    [Inject]
    private StatusFeed Feed { get; set; } = default!;

    [Inject]
    protected TimeProvider Time { get; set; } = default!;

    public void Dispose()
    {
        _disposed.Cancel();
        _disposed.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <inheritdoc/>
    protected override async Task OnInitializedAsync()
    {
        CancellationToken ct = _disposed.Token; // Must come first, because it can no longer be read after the page has been closed.
        await OnRefreshAsync(ct);
        if (RendererInfo.IsInteractive)
            _ = RefreshAsync(ct);
    }

    /// <summary>
    /// Updates the data that cannot be read while rendering, because reading it takes time.
    /// </summary>
    /// <param name="ct">Cancelled when the page is closed.</param>
    protected virtual Task OnRefreshAsync(CancellationToken ct) => Task.CompletedTask;

    private async Task RefreshAsync(CancellationToken ct)
    {
        try
        {
            while (true)
            {
                Task change = Feed.NextChange;
                await Task.WhenAny(change, Task.Delay(MaxPause, Time, ct));
                ct.ThrowIfCancellationRequested();

                await InvokeAsync(async () =>
                {
                    await OnRefreshAsync(ct);
                    StateHasChanged();
                });
                await Task.Delay(MinPause, Time, ct);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException && ct.IsCancellationRequested)
        {
            // The page has been closed.
        }
    }
}

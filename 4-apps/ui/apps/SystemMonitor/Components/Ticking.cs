using Microsoft.AspNetCore.Components;

namespace SystemMonitor.Components;

/// <summary>A page that samples on the monitor's tick while it is shown: <see cref="OnTick"/> on the UI thread, then a render.</summary>
public abstract class Ticking : ComponentBase, IDisposable
{
    [Inject] protected MonitorFeed Feed { get; set; }

    protected override void OnInitialized()
    {
        Feed.Take();
        OnTick();
        Feed.Ticked += Ticked;
    }

    /// <summary>The feed has taken its new sample; the page samples what else it shows.</summary>
    protected abstract void OnTick();

    private void Ticked() => InvokeAsync(() =>
    {
        Feed.Take();
        OnTick();
        StateHasChanged();
    });

    public virtual void Dispose() => Feed.Ticked -= Ticked;
}

namespace SystemMonitor;

/// <summary>The os.net app the monitor runs in: the desktop's, when it is one of its views (Desktop-Plan.md §3.2 A); 0 when not known.</summary>
/// <remarks>Stopping that app stops the desktop and every view in it, this one included; the table says so.</remarks>
public sealed record MonitorHost(int AppId);

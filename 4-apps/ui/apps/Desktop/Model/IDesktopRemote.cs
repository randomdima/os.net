namespace Desktop;

/// <summary>
/// How the desktop is reached from other machines (Desktop-Plan.md §4.4, §4.6): the remote mode it started with, whether
/// its mirror serves, and its viewers. The sidebar's remote widget shows it.
/// </summary>
/// <remarks>
/// The mode is applied at the desktop's start (Desktop-Plan §9, DT7): a change in the settings store shows as
/// <see cref="RemoteStatus.Next"/> until the desktop starts again. Implemented at native startup
/// (<c>NativeDesktopRemote</c>, over Blazor Native's web mirror and os.net's settings store).
/// </remarks>
public interface IDesktopRemote
{
    RemoteStatus Status { get; }

    /// <summary>The status changed: a viewer came or went, the mirror began serving, or the stored mode changed. Raised on any thread.</summary>
    event Action Changed;
}

/// <param name="Mode">The mode the desktop started with: <c>local</c>, <c>mirror</c>, <c>web</c> or <c>mirror+web</c>.</param>
/// <param name="Serving">Whether the mirror listens: false in a mode without it, or when it could not listen.</param>
/// <param name="Viewers">The browsers showing the desktop now (a viewer's frames of views not counted).</param>
/// <param name="Url">The viewers' URL for another machine (the first address other than the loopback, else the loopback's); null while it serves nothing.</param>
/// <param name="Next">The stored mode, when it differs from <paramref name="Mode"/>: it applies at the desktop's next start. Null otherwise.</param>
public sealed record RemoteStatus(string Mode, bool Serving, int Viewers, string Url, string Next)
{
    public static readonly RemoteStatus Local = new RemoteStatus("local", false, 0, null, null);

    /// <summary>Whether the widget shows: a remote mode on, or one coming at the next start.</summary>
    public bool Shown => Mode != "local" || Next != null;
}

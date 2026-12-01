namespace OsNet.Apps
{
    /// <summary>
    /// The nucleus log's history (Remote-Diagnostics-Plan.md A1): what the nucleus and the host logged, one stream of text
    /// whose characters are numbered from boot. A reader keeps the position after what it read and asks again from there.
    /// </summary>
    public interface ILogHistory
    {
        /// <summary>
        /// At most <paramref name="maxCharacters"/> of the history from <paramref name="position"/> on. The history keeps
        /// only its newest part: from a position no longer kept it reads from the oldest one kept, and the result's
        /// <see cref="LogText.Start"/> says how much was missed. A position past the end is another boot's: it reads
        /// from the oldest one kept too.
        /// </summary>
        LogText Read(long position, int maxCharacters);

        /// <summary>The position after the newest character: where a reader that wants only what comes next starts.</summary>
        long End { get; }
    }

    /// <summary>A stretch of <see cref="ILogHistory"/>: <see cref="Text"/> runs from <see cref="Start"/> to <see cref="End"/>.</summary>
    public sealed class LogText
    {
        public long Start { get; init; }

        /// <summary>ASCII; anything else was logged as '?'.</summary>
        public string Text { get; init; }

        /// <summary>The position after <see cref="Text"/>: where the next read continues.</summary>
        public long End => Start + Text.Length;
    }
}

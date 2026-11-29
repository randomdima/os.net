namespace OsNet.Host
{
    /// <summary>The shell and its restart policy (configuration section <c>Shell</c>, e.g. <c>Shell.MaxFailures=5</c> on the kernel command line).</summary>
    public sealed class ShellOptions
    {
        public const string Section = "Shell";

        /// <summary>Failed sessions within <see cref="FailureWindowSeconds"/> after which the host stops for the recovery shell.</summary>
        public int MaxFailures { get; set; } = 3;

        public int FailureWindowSeconds { get; set; } = 60;

        /// <summary>False runs the host without a shell (the nucleus's tests, which use the console themselves).</summary>
        public bool Enabled { get; set; } = true;
    }
}

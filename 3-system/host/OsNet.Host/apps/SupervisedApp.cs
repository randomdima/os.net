using System;

namespace OsNet.Host.Apps
{
    /// <summary>
    /// One app of <c>Apps:Supervise</c> (<c>NAME</c> or <c>NAME@PORT/PATH</c>) and its health checks' count
    /// (Remote-Diagnostics-Plan.md A7): pure, so the unit tests drive it.
    /// </summary>
    /// <remarks>
    /// A check is an HTTP GET of <c>http://127.0.0.1:PORT/PATH</c>, every <see cref="ProbeSeconds"/> once
    /// <see cref="GraceSeconds"/> have passed since the instance started; <see cref="FailuresToRestart"/> failures in a row
    /// restart it. The admin service listens under a second after its start on the device and in QEMU, its coldest start
    /// included (§9, A1), so the grace is thirty times that; three failures a probe apart are half a minute of a service
    /// that does not answer.
    /// </remarks>
    public sealed class SupervisedApp
    {
        public const int ProbeSeconds = 10, GraceSeconds = 30, FailuresToRestart = 3;

        private int _instance = -1;
        private long _startedAt, _nextProbe;
        private int _failures;

        private SupervisedApp(string name, int port, string path)
        {
            Name = name;
            Port = port;
            Path = path;
        }

        public string Name { get; }

        /// <summary>The port its health check asks on; 0 for none.</summary>
        public int Port { get; }

        public string Path { get; }

        /// <summary>Whether an instance of it ran under the supervisor: only an app that ran is started again.</summary>
        public bool Seen { get; set; }

        public static SupervisedApp Parse(string spec)
        {
            int at = spec.IndexOf('@');
            if (at < 0)
                return spec.Length == 0 ? null : new SupervisedApp(spec, 0, null);
            int slash = spec.IndexOf('/', at);
            string port = slash < 0 ? spec.Substring(at + 1) : spec.Substring(at + 1, slash - at - 1);
            if (at == 0 || !int.TryParse(port, out int number) || number is <= 0 or > 65535)
                return null;
            return new SupervisedApp(spec.Substring(0, at), number, slash < 0 ? "/" : spec.Substring(slash));
        }

        /// <summary>Instance <paramref name="id"/> runs at <paramref name="nowMilliseconds"/>: a new one starts its grace and count afresh.</summary>
        public void Running(int id, long nowMilliseconds)
        {
            Seen = true;
            if (id == _instance)
                return;
            _instance = id;
            _startedAt = nowMilliseconds;
            _nextProbe = nowMilliseconds + GraceSeconds * 1000L;
            _failures = 0;
        }

        /// <summary>Whether a health check is due; if so, the next one is a probe period later.</summary>
        public bool ProbeDue(long nowMilliseconds)
        {
            if (Port == 0 || nowMilliseconds < _nextProbe)
                return false;
            _nextProbe = nowMilliseconds + ProbeSeconds * 1000L;
            return true;
        }

        /// <returns>True when this check makes <see cref="FailuresToRestart"/> failures in a row: restart it.</returns>
        public bool Checked(bool healthy)
        {
            _failures = healthy ? 0 : _failures + 1;
            return _failures >= FailuresToRestart;
        }

        public int Failures => _failures;

        /// <summary>
        /// Whether a check's answer, from its status line, shows the server serving: any HTTP status below 500. A 404 passes,
        /// so an admin service from an older data disk, which a reload keeps and which has no <c>/health</c>, is not
        /// restarted over and over.
        /// </summary>
        public static bool Healthy(string answer)
            => answer.Length >= 12 && answer.StartsWith("HTTP/1.", StringComparison.Ordinal) && answer[9] is >= '1' and <= '4';

        public long StartedAt => _startedAt;

        public override string ToString() => Port == 0 ? Name : FormattableString.Invariant($"{Name}@{Port}{Path}");
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using OsNet.Drivers.Amd.Gfx;

namespace OsNet.Drivers.Amd
{
    public enum GpuIncidentKind
    {
        /// <summary>A queue's fence did not come in time (amdgpu's job timeout).</summary>
        Hang,
        /// <summary>MMHUB's protection fault: a client outside the graphics core (the display, the PSP).</summary>
        VmFault,
        /// <summary>The GC hub's protection fault (UTCL2): the CP, SDMA or a shader read or wrote an address VMID 0 does not map.</summary>
        GcFault,
        /// <summary>The SQ's error interrupt: a wave's illegal instruction or memory violation.</summary>
        ShaderError,
        /// <summary>The CP's bad-opcode or privilege fault on a queue.</summary>
        CpFault,
        /// <summary>SDMA's queue-hang watchdog.</summary>
        SdmaWatchdog,
    }

    /// <summary>
    /// A hang or a fault, named by the queue and the submissions that were running when it was handled (GPU-Device-Plan.md
    /// R13a): the suspects, and what the driver and the backend did about it.
    /// </summary>
    /// <remarks>
    /// A fault's interrupt is handled on the IH's thread a little after the GPU raised it, so the running submission is the
    /// one charged; when the queue had finished by then, the last one it finished is. A shader's fault does not say which
    /// queue ran the wave, so every queue running shaders then is a suspect.
    /// </remarks>
    public sealed class GpuIncident(long number, GpuIncidentKind kind, string queue, IReadOnlyList<SubmissionInfo> suspects, string detail)
    {
        private string _outcome;

        public long Number => number;
        public GpuIncidentKind Kind => kind;

        /// <summary>The queue it is charged to, or null when its source names none.</summary>
        public string Queue => queue;

        public IReadOnlyList<SubmissionInfo> Suspects => suspects;
        public string Detail => detail;

        /// <summary>When it was recorded, in <see cref="Stopwatch"/> ticks.</summary>
        public long At { get; } = Stopwatch.GetTimestamp();

        /// <summary>What was done about it, as each step adds.</summary>
        public string Outcome => Volatile.Read(ref _outcome);

        /// <summary>The one owner every suspect shares (an app's session), or null when there are none, several, or only the driver's own work.</summary>
        public object Guilty
        {
            get
            {
                object owner = null;
                foreach (SubmissionInfo suspect in suspects)
                {
                    if (suspect.Owner == null || owner != null && !ReferenceEquals(owner, suspect.Owner))
                        return null;
                    owner = suspect.Owner;
                }
                return owner;
            }
        }

        /// <summary>Every distinct owner among the suspects.</summary>
        public IEnumerable<object> Owners => suspects.Where(s => s.Owner != null).Select(s => s.Owner).Distinct(ReferenceEqualityComparer.Instance);

        /// <summary>Adds what a step did: "queue reset", "the app's device lost", …</summary>
        public void Resolve(string step)
        {
            string current, next;
            do
            {
                current = Volatile.Read(ref _outcome);
                next = current == null ? step : current + "; " + step;
            }
            while (Interlocked.CompareExchange(ref _outcome, next, current) != current);
        }

        public override string ToString()
            => $"incident {number}: {Name(kind)}{(queue != null ? " on " + queue : "")}: " +
               (suspects.Count == 0 ? "no submission running" : string.Join(", ", suspects)) +
               $"; {detail}{(Outcome != null ? " => " + Outcome : "")}";

        public static string Name(GpuIncidentKind kind) => kind switch
        {
            GpuIncidentKind.Hang => "hang",
            GpuIncidentKind.VmFault => "MMHUB fault",
            GpuIncidentKind.GcFault => "GC fault",
            GpuIncidentKind.ShaderError => "shader error",
            GpuIncidentKind.CpFault => "CP fault",
            GpuIncidentKind.SdmaWatchdog => "SDMA watchdog",
            _ => kind.ToString(),
        };
    }

    /// <summary>
    /// The driver's record of hangs and faults (GPU-Device-Plan.md R13a): the last <see cref="Kept"/> in full, counts by
    /// kind since the start; <see cref="Raised"/> tells the host (a warning in the log) and the Vulkan backend (the guilty
    /// app's device lost) at once, on the thread that found it, which may be the IH's: handlers must not block.
    /// </summary>
    public sealed class GpuIncidents
    {
        public const int Kept = 32;

        private readonly Lock _lock = new Lock();
        private readonly Queue<GpuIncident> _recent = new();
        private readonly long[] _counts = new long[(int)GpuIncidentKind.SdmaWatchdog + 1];
        private long _number;

        /// <summary>Every incident as it is recorded.</summary>
        public event Action<GpuIncident> Raised;

        public long Count => Interlocked.Read(ref _number);

        public long CountOf(GpuIncidentKind kind) => Interlocked.Read(ref _counts[(int)kind]);

        public GpuIncident Record(GpuIncidentKind kind, string queue, IReadOnlyList<SubmissionInfo> suspects, string detail)
        {
            var incident = new GpuIncident(Interlocked.Increment(ref _number), kind, queue, suspects ?? [], detail);
            Interlocked.Increment(ref _counts[(int)kind]);
            lock (_lock)
            {
                _recent.Enqueue(incident);
                if (_recent.Count > Kept)
                    _recent.Dequeue();
            }
            Raised?.Invoke(incident);
            return incident;
        }

        public IReadOnlyList<GpuIncident> Recent()
        {
            lock (_lock)
                return [.. _recent];
        }

        /// <summary>One line: the counts by kind, or that there were none.</summary>
        public string Summary()
        {
            if (Count == 0)
                return "incidents: none";
            IEnumerable<string> kinds = Enumerable.Range(0, _counts.Length).Select(i => (GpuIncidentKind)i).Where(k => CountOf(k) > 0).Select(k => $"{CountOf(k)} {GpuIncident.Name(k)}");
            return $"incidents: {Count} ({string.Join(", ", kinds)})";
        }
    }
}

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using OsNet.Drivers.Amd.Registers;

namespace OsNet.Drivers.Amd.Registers
{
    /// <summary>A bring-up step met an answer it did not expect; the steps after it were not taken (GPU-Device-Plan.md §4.3).</summary>
    public sealed class BringUpStoppedException(string message) : Exception(message)
    {
        /// <summary>What the stop that followed left for the next instance, when the driver's start threw it.</summary>
        public GpuHandOff Left { get; init; }
    }

    /// <summary>
    /// The bring-up's register traffic, logged one exchange at a time (GPU-Device-Plan.md §4.3): each write with the
    /// value it replaced and the value read back, each handshake with its answer and how long it took. The first write
    /// to a register keeps the value found there, so <see cref="PutBack"/> leaves the GPU as the firmware left it.
    /// </summary>
    /// <remarks>
    /// A read-back that differs from what was written, in the bits the caller says must hold, and a handshake that does
    /// not answer in time, stop the bring-up (<see cref="BringUpStoppedException"/>): nothing is guessed. Requests
    /// (<see cref="Request"/>) are not read back and not put back: writing them starts an operation, such as a TLB
    /// invalidation, instead of setting state.
    /// </remarks>
    public sealed class RegisterLog(AmdMmio mmio, Action<string> log)
    {
        /// <summary>amdgpu's <c>usec_timeout</c>.</summary>
        public static readonly TimeSpan HandshakeTimeout = TimeSpan.FromMilliseconds(100);

        private readonly Lock _lock = new Lock();
        private readonly List<(Register Register, string Name, uint Found, bool Port)> _found = [];
        private readonly HashSet<uint> _touched = [];

        public AmdMmio Mmio => mmio;

        /// <summary>Register writes so far, requests included.</summary>
        public int Writes { get; private set; }

        /// <summary>Registers whose found value <see cref="PutBack"/> restores.</summary>
        public int Touched
        {
            get
            {
                lock (_lock)
                    return _found.Count;
            }
        }

        public void Line(string text) => log(text);

        public uint Read(Register register, [CallerArgumentExpression(nameof(register))] string name = null)
        {
            Reachable(register, name);
            return mmio.Read(register);
        }

        /// <summary>A read worth recording: the value goes to the log.</summary>
        public uint Inspect(Register register, [CallerArgumentExpression(nameof(register))] string name = null)
        {
            uint value = Read(register, name);
            log($"  {Short(name)}: 0x{value:x8}");
            return value;
        }

        /// <summary>Writes <paramref name="value"/>, reads it back and stops unless the bits in <paramref name="mustHold"/> came back as written.</summary>
        public void Write(Register register, uint value, uint mustHold = uint.MaxValue,
            [CallerArgumentExpression(nameof(register))] string name = null)
        {
            Reachable(register, name);
            uint before = mmio.Read(register);
            lock (_lock)
            {
                if (_touched.Add(register.Address))
                    _found.Add((register, Short(name), before, false));
            }
            mmio.Write(register, value);
            Writes++;
            uint back = mmio.Read(register);
            log($"  {Short(name)} ({register}): 0x{before:x8} -> 0x{value:x8}, reads 0x{back:x8}");
            if (((back ^ value) & mustHold) != 0)
                throw new BringUpStoppedException($"{Short(name)} reads 0x{back:x8} after 0x{value:x8} was written (bits 0x{mustHold:x8} must hold)");
        }

        /// <summary><see cref="Modify"/> for a register of NBIO's PCIe port space (<see cref="AmdMmio.WritePort"/>), put back the same way.</summary>
        public uint ModifyPort(Register register, uint mask, uint bits, [CallerArgumentExpression(nameof(register))] string name = null)
        {
            Reachable(register, name);
            uint before = mmio.ReadPort(register), value = (before & ~mask) | (bits & mask);
            lock (_lock)
            {
                if (_touched.Add(register.Address))
                    _found.Add((register, Short(name), before, true));
            }
            mmio.WritePort(register, value);
            Writes++;
            uint back = mmio.ReadPort(register);
            log($"  {Short(name)} ({register}, port): 0x{before:x8} -> 0x{value:x8}, reads 0x{back:x8}");
            if (((back ^ value) & mask) != 0)
                throw new BringUpStoppedException($"{Short(name)} reads 0x{back:x8} after 0x{value:x8} was written (bits 0x{mask:x8} must hold)");
            return value;
        }

        /// <summary>Changes the bits of <paramref name="mask"/> to <paramref name="bits"/>' and keeps the rest (amdgpu's read, <c>REG_SET_FIELD</c>, write).</summary>
        public uint Modify(Register register, uint mask, uint bits, [CallerArgumentExpression(nameof(register))] string name = null)
        {
            uint value = (Read(register, name) & ~mask) | (bits & mask);
            Write(register, value, mask, name);
            return value;
        }

        /// <summary>A write that starts an operation; neither read back nor put back.</summary>
        public void Request(Register register, uint value, [CallerArgumentExpression(nameof(register))] string name = null)
        {
            Reachable(register, name);
            mmio.Write(register, value);
            Writes++;
            log($"  {Short(name)} ({register}) <- 0x{value:x8}");
        }

        /// <summary>
        /// Polls until the bits of <paramref name="mask"/> read <paramref name="expected"/>, and returns the value; stops the
        /// bring-up if they do not within <see cref="HandshakeTimeout"/>.
        /// </summary>
        public uint Await(Register register, uint mask, uint expected, [CallerArgumentExpression(nameof(register))] string name = null)
            => Await(register, mask, expected, HandshakeTimeout, name);

        /// <summary><see cref="Await(Register, uint, uint, string)"/> with a timeout of the caller's.</summary>
        public uint Await(Register register, uint mask, uint expected, TimeSpan timeout, [CallerArgumentExpression(nameof(register))] string name = null)
        {
            Reachable(register, name);
            long started = Stopwatch.GetTimestamp();
            uint value;
            int polls = 0;
            while (((value = mmio.Read(register)) & mask) != expected)
            {
                polls++;
                if (Stopwatch.GetElapsedTime(started) > timeout)
                {
                    log($"  {Short(name)}: 0x{value:x8}, still not 0x{expected:x8} in 0x{mask:x8} after {polls} polls");
                    throw new BringUpStoppedException($"{Short(name)} did not answer 0x{expected:x} in 0x{mask:x} within {timeout.TotalMilliseconds} ms (last 0x{value:x8})");
                }
                Thread.SpinWait(20);
            }
            log($"  {Short(name)}: 0x{value:x8} after {polls} polls, {Stopwatch.GetElapsedTime(started).TotalMicroseconds:F1} µs");
            return value;
        }

        /// <summary>amdgpu's <c>udelay()</c>: a wait too short for the scheduler, spun.</summary>
        public static void Delay(TimeSpan time)
        {
            long started = Stopwatch.GetTimestamp();
            while (Stopwatch.GetElapsedTime(started) < time)
                Thread.SpinWait(20);
        }

        /// <summary>Writes back every register's found value, the last written first; returns how many.</summary>
        public int PutBack()
        {
            (Register Register, string Name, uint Found, bool Port)[] found;
            lock (_lock)
            {
                found = _found.ToArray();
                _found.Clear();
                _touched.Clear();
            }
            for (int i = found.Length - 1; i >= 0; i--)
            {
                (Register register, string name, uint value, bool port) = found[i];
                if (port)
                    mmio.WritePort(register, value);
                else
                    mmio.Write(register, value);
                log($"  {name} ({register}) put back: 0x{value:x8}, reads 0x{(port ? mmio.ReadPort(register) : mmio.Read(register)):x8}");
            }
            return found.Length;
        }

        private static void Reachable(Register register, string name)
        {
            if (!register.IsPresent)
                throw new BringUpStoppedException($"{Short(name)} is absent in this IP version, or its base is not in the discovery table");
        }

        /// <summary>The register's name as the caller wrote it, without the object it was reached through.</summary>
        private static string Short(string expression)
        {
            if (expression == null)
                return "?";
            int dot = expression.IndexOf('.');
            return dot < 0 ? expression : expression[(dot + 1)..];
        }
    }
}

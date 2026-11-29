using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using OsNet.Apps;
using OsNet.Platform;

namespace OsNet.Host.Apps
{
    /// <summary>
    /// An app's captured standard output and error (System-UI-Plan.md U5.1): the newest characters in a ring, the serial log
    /// given every write as the console would have been, and a forwarding writer if one was asked for.
    /// </summary>
    internal sealed class AppOutput(int capacity, TextWriter forward) : IAppOutput, ITextSink
    {
        private readonly char[] _ring = new char[Math.Max(capacity, 1)];
        private readonly Lock _lock = new Lock();
        private long _written;
        private TaskCompletionSource _waiting;

        public long Written => Interlocked.Read(ref _written);

        public long Oldest => Math.Max(0, Written - _ring.Length);

        public void Write(ReadOnlySpan<char> text)
        {
            Nucleus.Log(text);
            TaskCompletionSource waiting;
            lock (_lock)
            {
                ReadOnlySpan<char> kept = text.Length > _ring.Length ? text.Slice(text.Length - _ring.Length) : text;
                int start = (int)((_written + text.Length - kept.Length) % _ring.Length);
                int first = Math.Min(kept.Length, _ring.Length - start);
                kept.Slice(0, first).CopyTo(_ring.AsSpan(start));
                kept.Slice(first).CopyTo(_ring);
                Interlocked.Add(ref _written, text.Length);
                waiting = _waiting;
                _waiting = null;
            }
            waiting?.TrySetResult();
            try
            {
                forward?.Write(text);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
            }
        }

        public string Read(long position)
        {
            lock (_lock)
            {
                long from = Math.Max(position, Math.Max(0, _written - _ring.Length));
                int length = (int)Math.Max(0, _written - from);
                if (length == 0)
                    return "";
                int start = (int)(from % _ring.Length);
                int first = Math.Min(length, _ring.Length - start);
                return string.Concat(_ring.AsSpan(start, first), _ring.AsSpan(0, length - first));
            }
        }

        public Task WaitForOutputAsync(long position, CancellationToken cancellationToken = default)
        {
            Task waiting;
            lock (_lock)
            {
                if (_written > position)
                    return Task.CompletedTask;
                waiting = (_waiting ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
            return waiting.WaitAsync(cancellationToken);
        }
    }
}

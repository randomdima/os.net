using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using OsNet.Storage;

namespace OsNet.Platform
{
    /// <summary>
    /// An open descriptor (OS-Plan.md §3.6): a file, the console or a socket, each with its own read, write, seek and
    /// status. Results are counts, or a negative PAL errno.
    /// </summary>
    public abstract class Descriptor
    {
        // Interop.Sys.FileTypes
        protected const int TypeDirectory = 0x4000;
        protected const int TypeCharacterDevice = 0x2000;
        protected const int TypeRegular = 0x8000;
        protected const int TypeSocket = 0xC000;

        public abstract int Read(Span<byte> destination);
        public abstract int Write(ReadOnlySpan<byte> source);

        public virtual int ReadAt(long position, Span<byte> destination) => -Errno.ESPIPE;
        public virtual int WriteAt(long position, ReadOnlySpan<byte> source) => -Errno.ESPIPE;

        /// <returns>The new position, or a negative errno.</returns>
        public virtual long Seek(long offset, int whence) => -Errno.ESPIPE;

        public virtual int SetLength(long length) => -Errno.EINVAL;

        /// <summary>stat's file type bits, size, times and identity.</summary>
        public abstract void Describe(out int type, out VfsNode node);

        /// <summary>Releases what the descriptor holds; 0 or a negative errno.</summary>
        public virtual int Close() => 0;
    }

    /// <summary>A file or directory of the VFS, with its own position.</summary>
    public sealed class FileDescriptor(VfsNode node, bool readable, bool writable) : Descriptor
    {
        private long _position;

        public VfsNode Node => node;
        public bool Writable => writable;

        public override int Read(Span<byte> destination)
        {
            int read = ReadAt(Interlocked.Read(ref _position), destination);
            if (read > 0)
                Interlocked.Add(ref _position, read);
            return read;
        }

        public override int ReadAt(long position, Span<byte> destination)
        {
            if (!readable)
                return -Errno.EBADF;
            if (node.IsDirectory)
                return -Errno.EISDIR;
            return node.Read(position, destination);
        }

        public override int Write(ReadOnlySpan<byte> source)
        {
            int written = WriteAt(Interlocked.Read(ref _position), source);
            if (written > 0)
                Interlocked.Add(ref _position, written);
            return written;
        }

        public override int WriteAt(long position, ReadOnlySpan<byte> source)
        {
            if (!writable)
                return -Errno.EBADF;
            int error = node.Write(position, source);
            return error != 0 ? -error : source.Length;
        }

        public override long Seek(long offset, int whence)
        {
            long position = whence switch
            {
                0 => offset,
                1 => Interlocked.Read(ref _position) + offset,
                2 => node.Length + offset,
                _ => -1,
            };
            if (position < 0)
                return -Errno.EINVAL;
            Interlocked.Exchange(ref _position, position);
            return position;
        }

        public override int SetLength(long length)
        {
            if (!writable)
                return -Errno.EBADF;
            int error = node.SetLength(length);
            return error != 0 ? -error : 0;
        }

        public override void Describe(out int type, out VfsNode described)
        {
            type = node.IsDirectory ? TypeDirectory : TypeRegular;
            described = node;
        }
    }

    /// <summary>The terminal as standard input, output and error: reads return a line at a time, writes decode UTF-8.</summary>
    public sealed class ConsoleDescriptor(Terminal terminal) : Descriptor
    {
        private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();
        private readonly Lock _outputLock = new Lock();
        private readonly Lock _inputLock = new Lock();
        private byte[] _pendingInput = Array.Empty<byte>();
        private int _pendingOffset;

        /// <summary>Bytes of the current input line, waiting for the next line when it is used up; 0 for end of input (Ctrl+C).</summary>
        public override int Read(Span<byte> destination)
        {
            lock (_inputLock)
            {
                if (_pendingOffset == _pendingInput.Length)
                {
                    string line = terminal.ReadLine();
                    if (line == null)
                        return 0;
                    _pendingInput = Encoding.UTF8.GetBytes(line + "\n");
                    _pendingOffset = 0;
                }
                int count = Math.Min(destination.Length, _pendingInput.Length - _pendingOffset);
                _pendingInput.AsSpan(_pendingOffset, count).CopyTo(destination);
                _pendingOffset += count;
                return count;
            }
        }

        /// <summary>Writes UTF-8 text; a character split across writes is completed by the next one.</summary>
        public override int Write(ReadOnlySpan<byte> source)
        {
            int length = source.Length;
            lock (_outputLock)
            {
                Span<char> chars = stackalloc char[256];
                while (!source.IsEmpty)
                {
                    _decoder.Convert(source, chars, flush: false, out int bytesUsed, out int charsUsed, out _);
                    terminal.Write(chars.Slice(0, charsUsed));
                    source = source.Slice(bytesUsed);
                    if (bytesUsed == 0 && charsUsed == 0)
                        break;
                }
            }
            return length;
        }

        public override void Describe(out int type, out VfsNode node)
        {
            type = TypeCharacterDevice;
            node = null;
        }

        /// <summary>The console stays open for the next app.</summary>
        public override int Close() => 0;
    }

    /// <summary>A socket of the nucleus's network stack (until P5), under the number this table gave it.</summary>
    public sealed unsafe class SocketDescriptor(nint fd) : Descriptor
    {
        public override int Read(Span<byte> destination)
        {
            fixed (byte* buffer = destination)
                return Result(Nucleus.SocketRead(fd, buffer, destination.Length));
        }

        public override int Write(ReadOnlySpan<byte> source)
        {
            fixed (byte* buffer = source)
                return Result(Nucleus.SocketWrite(fd, buffer, source.Length));
        }

        public override void Describe(out int type, out VfsNode node)
        {
            type = TypeSocket;
            node = null;
        }

        public override int Close() => Result(Nucleus.SocketClose(fd));

        /// <summary>The nucleus reports failure as -1 with errno set.</summary>
        private static int Result(int result) => result < 0 ? -Nucleus.GetErrNo() : result;
    }

    /// <summary>
    /// Open descriptors by number, one table for files, the console and sockets (OS-Plan.md §3.6). 0, 1 and 2 are the
    /// console. Per app scope from P6; one for the whole system until then.
    /// </summary>
    public sealed class DescriptorTable
    {
        private const int FirstNumber = 3;

        private readonly Dictionary<nint, Descriptor> _open = new Dictionary<nint, Descriptor>();
        private readonly Lock _lock = new Lock();
        private long _next = FirstNumber;

        public DescriptorTable(Terminal terminal)
        {
            var console = new ConsoleDescriptor(terminal);
            _open.Add(0, console);
            _open.Add(1, console);
            _open.Add(2, console);
        }

        /// <summary>A number no descriptor uses, for one about to be opened under it (<see cref="Install"/>).</summary>
        public nint Reserve() => (nint)Interlocked.Increment(ref _next) - 1;

        public void Install(nint number, Descriptor descriptor)
        {
            lock (_lock)
                _open.Add(number, descriptor);
        }

        public nint Add(Descriptor descriptor)
        {
            nint number = Reserve();
            Install(number, descriptor);
            return number;
        }

        public Descriptor Get(nint number)
        {
            lock (_lock)
                return _open.TryGetValue(number, out Descriptor descriptor) ? descriptor : null;
        }

        /// <summary>Takes the descriptor out of the table (the console stays); null if there was none.</summary>
        public Descriptor Remove(nint number)
        {
            lock (_lock)
            {
                if (!_open.TryGetValue(number, out Descriptor descriptor))
                    return null;
                if (descriptor is not ConsoleDescriptor)
                    _open.Remove(number);
                return descriptor;
            }
        }
    }
}

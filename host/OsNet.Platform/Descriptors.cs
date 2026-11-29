using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using OsNet.Storage;

namespace OsNet.Platform
{
    /// <summary>
    /// An open descriptor (OS-Plan.md §3.6): a file, the console or a socket, each with its own read, write, seek, poll
    /// and status. Results are counts, or a negative PAL errno.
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

        // poll(2) events (Interop.Sys.PollEvents)
        public const short PollIn = 0x1;
        public const short PollOut = 0x4;
        public const short PollErr = 0x8;
        public const short PollHup = 0x10;
        public const short PollNval = 0x20;

        /// <summary>The poll events that hold now. Files are always ready, as POSIX has them.</summary>
        public virtual short Poll() => PollIn | PollOut;

        /// <summary>stat's file type bits, size, times and identity.</summary>
        public abstract void Describe(out int type, out VfsNode node);

        /// <summary>Releases what the descriptor holds; 0 or a negative errno.</summary>
        public virtual int Close() => 0;

        /// <summary>The app that opened it (OS-Plan.md §3.7), whose stop closes it; 0 for the host's own.</summary>
        public int Owner { get; internal set; }
    }

    /// <summary>Where a <see cref="TextSinkDescriptor"/>'s text goes.</summary>
    public interface ITextSink
    {
        void Write(ReadOnlySpan<char> text);
    }

    /// <summary>An app's captured standard output or error (System-UI-Plan.md U5.1): UTF-8 decoded, handed to a sink.</summary>
    public sealed class TextSinkDescriptor(ITextSink sink) : Descriptor
    {
        private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();
        private readonly Lock _lock = new Lock();

        public override int Read(Span<byte> destination) => -Errno.EBADF;

        /// <summary>Writes UTF-8 text; a character split across writes is completed by the next one.</summary>
        public override int Write(ReadOnlySpan<byte> source)
        {
            int length = source.Length;
            lock (_lock)
            {
                Span<char> chars = stackalloc char[256];
                while (!source.IsEmpty)
                {
                    _decoder.Convert(source, chars, flush: false, out int bytesUsed, out int charsUsed, out _);
                    if (charsUsed != 0)
                        sink.Write(chars.Slice(0, charsUsed));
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
    }

    /// <summary>Standard input with nothing in it: reads end at once (an app whose output is captured reads no console).</summary>
    public sealed class EmptyInputDescriptor : Descriptor
    {
        public override int Read(Span<byte> destination) => 0;

        public override int Write(ReadOnlySpan<byte> source) => -Errno.EBADF;

        public override void Describe(out int type, out VfsNode node)
        {
            type = TypeCharacterDevice;
            node = null;
        }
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

        /// <summary>Writable; readable only while part of a line is left over, since the terminal cannot be asked without waiting.</summary>
        /// <remarks>Without the input lock, which a reader holds while it waits for a line.</remarks>
        public override short Poll() => (short)(PollOut | (Volatile.Read(ref _pendingOffset) != Volatile.Read(ref _pendingInput).Length ? PollIn : 0));

        /// <summary>The console stays open for the next app.</summary>
        public override int Close() => 0;
    }

    /// <summary>
    /// Open descriptors by number, one table for files, the console and sockets (OS-Plan.md §3.6). 0, 1 and 2 are the
    /// console. Numbers are not reused, and every descriptor but the console belongs to the app that opened it
    /// (<see cref="OsNet.Runtime.App.CurrentId"/>, or the listener's for an accepted socket): stopping the app closes them
    /// (<see cref="CloseOwnedBy"/>). One table, so a descriptor number means the same in every app (D31).
    /// </summary>
    /// <remarks>
    /// A host service that keeps a descriptor it opens while serving an app's call opens it under
    /// <c>App.Enter(null)</c>, or it is the app's and closes when the app stops.
    /// </remarks>
    public sealed class DescriptorTable
    {
        private const int FirstNumber = 3;

        private readonly Dictionary<nint, Descriptor> _open = new Dictionary<nint, Descriptor>();
        private readonly Dictionary<int, HashSet<nint>> _owned = new Dictionary<int, HashSet<nint>>();
        /// <summary>Apps' own descriptors 0–2, by app, in place of the console's (<see cref="SetStandard"/>).</summary>
        private readonly Dictionary<int, Descriptor[]> _standard = new Dictionary<int, Descriptor[]>();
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

        /// <param name="owner">The owning app; null for the calling app.</param>
        public void Install(nint number, Descriptor descriptor, int? owner = null)
        {
            descriptor.Owner = owner ?? OsNet.Runtime.App.CurrentId;
            lock (_lock)
            {
                _open.Add(number, descriptor);
                if (descriptor.Owner != 0)
                {
                    if (!_owned.TryGetValue(descriptor.Owner, out HashSet<nint> numbers))
                        _owned.Add(descriptor.Owner, numbers = new HashSet<nint>());
                    numbers.Add(number);
                }
            }
        }

        /// <param name="owner">The owning app; null for the calling app.</param>
        public nint Add(Descriptor descriptor, int? owner = null)
        {
            nint number = Reserve();
            Install(number, descriptor, owner);
            return number;
        }

        public Descriptor Get(nint number)
        {
            int app = number is >= 0 and <= 2 && Volatile.Read(ref _standardCount) != 0 ? OsNet.Runtime.App.CurrentId : 0;
            lock (_lock)
            {
                if (app != 0 && _standard.TryGetValue(app, out Descriptor[] standard))
                    return standard[number];
                return _open.TryGetValue(number, out Descriptor descriptor) ? descriptor : null;
            }
        }

        private int _standardCount;

        /// <summary>
        /// Gives app <paramref name="owner"/> descriptors 0, 1 and 2 of its own, in place of the console's, for its threads
        /// and for host code serving it (<see cref="OsNet.Runtime.App.CurrentId"/>). They are not in the table: closing them
        /// leaves them, as closing the console does.
        /// </summary>
        public void SetStandard(int owner, Descriptor input, Descriptor output, Descriptor error)
        {
            lock (_lock)
            {
                _standard[owner] = [input, output, error];
                _standardCount = _standard.Count;
            }
        }

        /// <summary>App <paramref name="owner"/> has the console's descriptors 0–2 again.</summary>
        public void ClearStandard(int owner)
        {
            lock (_lock)
            {
                _standard.Remove(owner);
                _standardCount = _standard.Count;
            }
        }

        /// <summary>Takes the descriptor out of the table (the console stays); null if there was none.</summary>
        public Descriptor Remove(nint number)
        {
            lock (_lock)
            {
                if (!_open.TryGetValue(number, out Descriptor descriptor))
                    return null;
                if (descriptor is not ConsoleDescriptor)
                {
                    _open.Remove(number);
                    if (descriptor.Owner != 0 && _owned.TryGetValue(descriptor.Owner, out HashSet<nint> numbers))
                        numbers.Remove(number);
                }
                return descriptor;
            }
        }

        /// <summary>How many descriptors app <paramref name="owner"/> has open.</summary>
        public int CountOwnedBy(int owner)
        {
            lock (_lock)
                return _owned.TryGetValue(owner, out HashSet<nint> numbers) ? numbers.Count : 0;
        }

        /// <summary>
        /// Closes every descriptor app <paramref name="owner"/> has open, as its process exit would: threads blocked on one
        /// wake with an error, sockets release their ports and buffers.
        /// </summary>
        /// <returns>How many were closed.</returns>
        public int CloseOwnedBy(int owner)
        {
            List<Descriptor> closing = new List<Descriptor>();
            lock (_lock)
            {
                if (!_owned.Remove(owner, out HashSet<nint> numbers))
                    return 0;
                foreach (nint number in numbers)
                {
                    if (_open.Remove(number, out Descriptor descriptor))
                        closing.Add(descriptor);
                }
            }
            foreach (Descriptor descriptor in closing)
                descriptor.Close();
            return closing.Count;
        }
    }
}

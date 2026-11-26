using System;
using System.Collections.Generic;
using System.Text;
using OsNet.Kernel.Console;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.FileSystems
{
    /// <summary>
    /// The console as a character device, behind the standard streams (descriptors 0, 1, 2). Reading returns one
    /// line at a time from the kernel's line editor (which echoes and handles backspace), as a terminal in
    /// canonical mode does; writing decodes UTF-8 onto the console (framebuffer and serial).
    /// </summary>
    internal sealed class ConsoleDevice : VfsNode
    {
        public static readonly ConsoleDevice Instance = new ConsoleDevice();

        private readonly Decoder _decoder = new UTF8Encoding(false).GetDecoder();
        private readonly System.Threading.Lock _lock = new System.Threading.Lock();
        private byte[] _pendingInput = Array.Empty<byte>();
        private int _pendingOffset;

        private ConsoleDevice() { }

        public override string Name => "console";
        public override bool IsDirectory => false;
        public override bool IsCharacterDevice => true;
        public override long Length => 0;
        public override long ModifiedUnixSeconds => 0;
        public override long Device => 2;
        public override long Inode => 1;
        public override bool IsWritable => true;

        public override List<VfsNode> Children() => new List<VfsNode>();

        /// <summary>Bytes of the current input line, waiting for the next line when it is used up; 0 for end of input (Ctrl+C).</summary>
        public override int Read(long position, Span<byte> destination)
        {
            lock (_lock)
            {
                if (_pendingOffset == _pendingInput.Length)
                {
                    string line = LineEditor.ReadLine();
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
        public override int Write(long position, ReadOnlySpan<byte> data)
        {
            lock (_lock)
            {
                Span<char> chars = stackalloc char[256];
                while (!data.IsEmpty)
                {
                    _decoder.Convert(data, chars, flush: false, out int bytesUsed, out int charsUsed, out _);
                    for (int i = 0; i < charsUsed; i++)
                        Log.WriteChar(chars[i]);
                    data = data.Slice(bytesUsed);
                    if (bytesUsed == 0 && charsUsed == 0)
                        break;
                }
            }
            return 0;
        }
    }
}

using System;
using System.Text;
using OsNet.Apps;

namespace OsNet.Host
{
    /// <summary>The host's <see cref="ILogHistory"/>: the nucleus's history of its log (<c>OsNetHost_LogRead</c>), as the terminal reads it.</summary>
    internal sealed unsafe class LogHistoryService : ILogHistory
    {
        /// <summary>Most one read copies; a reader that wants more reads again from the end of what it got.</summary>
        private const int MaxRead = 1024 * 1024;

        public long End
        {
            get
            {
                ulong end = ulong.MaxValue;
                Nucleus.LogRead(null, 0, &end);
                return (long)end;
            }
        }

        public LogText Read(long position, int maxCharacters)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(position);
            ulong end = (ulong)End;
            ulong next = (ulong)position > end ? 0 : (ulong)position;
            byte[] bytes = new byte[Math.Min((ulong)Math.Clamp(maxCharacters, 0, MaxRead), end - next)];
            int read;
            fixed (byte* buffer = bytes)
                read = Nucleus.LogRead(buffer, bytes.Length, &next);
            return new LogText { Start = (long)next - read, Text = Encoding.ASCII.GetString(bytes, 0, read) };
        }
    }
}

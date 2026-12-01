using System;
using System.Threading;
using OsNet.Devices;

namespace OsNet.Platform
{
    /// <summary>
    /// The console (OS-Plan.md §3.6): line-mode input with echo and editing over the nucleus's keyboard and serial input,
    /// and output to serial (the nucleus log) and to a screen once the host attaches one (<see cref="Attach"/>).
    /// </summary>
    /// <remarks>
    /// <para>Without a screen, output still reaches the framebuffer: the nucleus draws its log there whenever no terminal
    /// holds it (boot, the recovery shell). Input and output have separate locks, so a thread blocked reading a line never
    /// holds up another thread's output.</para>
    /// <para>On a machine without a serial port the screen is the log's only output, so an attached screen shows the whole
    /// log instead of the terminal's output alone: the boot so far from the nucleus's history, then whatever anyone logs.
    /// The terminal's own output reaches the screen through the log too, in order and at once; the rest within
    /// <see cref="LogPollMilliseconds"/>.</para>
    /// </remarks>
    public sealed unsafe class Terminal
    {
        public const int MaxLineLength = 200;
        private const char EndOfText = '\x03';
        private const int LogPollMilliseconds = 100;
        private const int LogChunkBytes = 16 * 1024;
        /// <summary>
        /// How much of the past an attached screen shows: the boot so far, not a history of MiB (a host restarted after a
        /// suites run), which would take the screen seconds to scroll through.
        /// </summary>
        private const ulong AttachLogBytes = 64 * 1024;

        private readonly Lock _outputLock = new Lock();
        private readonly Lock _inputLock = new Lock();
        private ITextScreen _screen;
        /// <summary>Whether <see cref="_screen"/> shows the log (no serial port), under the output lock.</summary>
        private bool _showsLog;
        private ulong _logPosition;
        private byte[] _logBytes;
        private char[] _logChars;
        private Thread _logPoller;

        /// <summary>From now on output also goes to <paramref name="screen"/>; on a machine without serial, the whole log does.</summary>
        public void Attach(ITextScreen screen)
        {
            lock (_outputLock)
            {
                _screen = screen;
                _showsLog = Nucleus.LogScreenOnly() != 0;
                if (!_showsLog)
                    return;
                _logBytes ??= new byte[LogChunkBytes];
                _logChars ??= new char[LogChunkBytes];
                ulong end = ulong.MaxValue;
                Nucleus.LogRead(null, 0, &end);
                _logPosition = end > AttachLogBytes ? end - AttachLogBytes : 0;
                ShowNewLog();
                if (_logPoller == null)
                {
                    _logPoller = new Thread(PollLog) { IsBackground = true, Name = "terminal log" };
                    _logPoller.Start();
                }
            }
        }

        /// <summary>Output goes to serial alone again (and the nucleus's framebuffer log, once the screen is released).</summary>
        public void Detach(ITextScreen screen)
        {
            lock (_outputLock)
            {
                if (_screen == screen)
                {
                    _screen = null;
                    _showsLog = false;
                }
            }
        }

        /// <summary>Under the output lock: what was logged since the last call, onto the screen.</summary>
        private void ShowNewLog()
        {
            int read;
            ulong position = _logPosition;
            do
            {
                fixed (byte* bytes = _logBytes)
                    read = Nucleus.LogRead(bytes, _logBytes.Length, &position);
                for (int i = 0; i < read; i++)
                    _logChars[i] = (char)_logBytes[i];
                _screen.Write(_logChars.AsSpan(0, read));
            }
            while (read == _logBytes.Length);
            _logPosition = position;
        }

        private void PollLog()
        {
            while (true)
            {
                Thread.Sleep(LogPollMilliseconds);
                lock (_outputLock)
                {
                    if (!_showsLog)
                    {
                        _logPoller = null;
                        return;
                    }
                    ShowNewLog();
                }
            }
        }

        /// <summary>The attached screen's size; 80x25 without one.</summary>
        public (int Columns, int Rows) Size
        {
            get
            {
                ITextScreen screen = Volatile.Read(ref _screen);
                return screen == null ? (80, 25) : (screen.Columns, screen.Rows);
            }
        }

        public void Write(ReadOnlySpan<char> text)
        {
            if (text.IsEmpty)
                return;
            lock (_outputLock)
            {
                fixed (char* chars = text)
                    Nucleus.Log(chars, text.Length);
                if (_showsLog)
                    ShowNewLog();
                else
                    _screen?.Write(text);
            }
        }

        /// <summary>
        /// Reads a line, echoing and editing it: Backspace, Delete, the left and right arrows, Home and End, as ANSI
        /// sequences (what serial terminals send, and what the input service types for those keys).
        /// </summary>
        /// <returns>The line without its terminator; null when Ctrl+C abandons it or the console belongs to another thread.</returns>
        public string ReadLine()
        {
            Span<char> line = stackalloc char[MaxLineLength];
            int length = 0, cursor = 0;
            lock (_inputLock)
            {
                while (true)
                {
                    int c = Nucleus.ConsoleRead();
                    if (c < 0)
                        return null;
                    switch ((char)c)
                    {
                        case '\n':
                            Write("\n");
                            return new string(line.Slice(0, length));
                        case '\b':
                            if (cursor > 0)
                            {
                                line.Slice(cursor, length - cursor).CopyTo(line.Slice(cursor - 1));
                                cursor--;
                                length--;
                                Write("\b");
                                Redraw(line, cursor, length, erased: 1);
                            }
                            continue;
                        case EndOfText:
                            Write("^C\n");
                            return null;
                        case Escape:
                            switch (ReadSequence())
                            {
                                case 'D' when cursor > 0:
                                    cursor--;
                                    Write("\b");
                                    break;
                                case 'C' when cursor < length:
                                    Write(line.Slice(cursor++, 1));
                                    break;
                                case 'H':
                                    for (; cursor > 0; cursor--)
                                        Write("\b");
                                    break;
                                case 'F':
                                    Write(line.Slice(cursor, length - cursor));
                                    cursor = length;
                                    break;
                                case '~' when cursor < length:      // Delete
                                    line.Slice(cursor + 1, length - cursor - 1).CopyTo(line.Slice(cursor));
                                    length--;
                                    Redraw(line, cursor, length, erased: 1);
                                    break;
                            }
                            continue;
                    }
                    if (c < ' ' || length == MaxLineLength)
                        continue;
                    line.Slice(cursor, length - cursor).CopyTo(line.Slice(cursor + 1));
                    line[cursor] = (char)c;
                    length++;
                    Write(line.Slice(cursor++, 1));
                    Redraw(line, cursor, length, erased: 0);
                }
            }
        }

        private const char Escape = '\x1b';

        /// <summary>
        /// The final character of an ANSI sequence after ESC: 'A'-'D' arrows, 'H' Home, 'F' End, '~' for "3~" (Delete);
        /// anything else is read and ignored.
        /// </summary>
        private static char ReadSequence()
        {
            int c = Nucleus.ConsoleRead();
            if (c != '[' && c != 'O')
                return '\0';
            int parameter = 0;
            while (true)
            {
                c = Nucleus.ConsoleRead();
                if (c < 0)
                    return '\0';
                if (c >= '0' && c <= '9')
                    parameter = parameter * 10 + (c - '0');
                else if (c == '~')
                    return parameter == 3 ? '~' : parameter is 1 or 7 ? 'H' : parameter is 4 or 8 ? 'F' : '\0';
                else
                    return (char)c;
            }
        }

        /// <summary>Rewrites the line from the cursor to its end (and blanks <paramref name="erased"/> cells past it), then puts the cursor back.</summary>
        private void Redraw(ReadOnlySpan<char> line, int cursor, int length, int erased)
        {
            Write(line.Slice(cursor, length - cursor));
            for (int i = 0; i < erased; i++)
                Write(" ");
            for (int i = cursor; i < length + erased; i++)
                Write("\b");
        }
    }
}

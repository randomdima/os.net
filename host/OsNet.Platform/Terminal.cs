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
    /// Without a screen, output still reaches the framebuffer: the nucleus draws its log there whenever no terminal holds
    /// it (boot, the recovery shell). Input and output have separate locks, so a thread blocked reading a line never
    /// holds up another thread's output.
    /// </remarks>
    public sealed unsafe class Terminal
    {
        public const int MaxLineLength = 200;
        private const char EndOfText = '\x03';

        private readonly Lock _outputLock = new Lock();
        private readonly Lock _inputLock = new Lock();
        private ITextScreen _screen;

        /// <summary>From now on output also goes to <paramref name="screen"/>.</summary>
        public void Attach(ITextScreen screen)
        {
            lock (_outputLock)
                _screen = screen;
        }

        /// <summary>Output goes to serial alone again (and the nucleus's framebuffer log, once the screen is released).</summary>
        public void Detach(ITextScreen screen)
        {
            lock (_outputLock)
            {
                if (_screen == screen)
                    _screen = null;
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
                _screen?.Write(text);
            }
        }

        /// <summary>Reads a line, echoing and editing it (Backspace).</summary>
        /// <returns>The line without its terminator; null when Ctrl+C abandons it or the console belongs to another thread.</returns>
        public string ReadLine()
        {
            Span<char> line = stackalloc char[MaxLineLength];
            Span<char> echo = stackalloc char[1];
            int length = 0;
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
                            if (length > 0)
                            {
                                length--;
                                Write("\b \b");
                            }
                            continue;
                        case EndOfText:
                            Write("^C\n");
                            return null;
                    }
                    if (c < ' ' || length == MaxLineLength)
                        continue;
                    line[length++] = (char)c;
                    echo[0] = (char)c;
                    Write(echo);
                }
            }
        }
    }
}

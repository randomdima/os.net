using System.Runtime.InteropServices;
using System.Text;
using OsNet.Kernel.Boot;
using OsNet.Kernel.Diagnostics;

namespace OsNet.Kernel.HostTests;

/// <summary>
/// The boot record's format (Remote-Diagnostics-Plan.md A6): a record is found only by its magic, version and header sum;
/// a sealed one's text checks against its sum until more than the slack is logged after the seal; the text comes back
/// oldest first across the ring's wrap, cleaned of bytes no log line holds; a reset from outside leaves it running.
/// </summary>
public sealed unsafe class BootRecordTests : IDisposable
{
    private const ulong TextBytes = 64 * 1024;

    private readonly byte* _window = (byte*)NativeMemory.AllocZeroed((nuint)BootRecordFormat.WindowBytes(TextBytes));

    public void Dispose() => NativeMemory.Free(_window);

    private BootRecordHeader* Header => (BootRecordHeader*)_window;

    /// <summary>Logs <paramref name="text"/> into the slot as <c>Log</c> does: ring position, then the end.</summary>
    private void Write(uint slot, string text)
    {
        byte* ring = BootRecordFormat.Text(_window, slot, TextBytes);
        foreach (byte b in Encoding.ASCII.GetBytes(text))
            ring[Header->TextEnd++ % TextBytes] = b;
    }

    private string Read(uint slot)
    {
        var output = new byte[TextBytes];
        fixed (byte* o = output)
        {
            ulong count = BootRecordFormat.Linearize(Header, BootRecordFormat.Text(_window, slot, TextBytes), o, TextBytes);
            return Encoding.ASCII.GetString(output, 0, (int)count);
        }
    }

    [Fact]
    public void A_new_record_is_found_and_running()
    {
        BootRecordFormat.Begin(Header, slot: 1, bootId: 0x1234, reloadBoot: 3, TextBytes);
        Write(1, "os.net: kernel entered\n");

        Assert.True(BootRecordFormat.HeaderValid(Header, TextBytes));
        Assert.Equal(BootEnd.Running, Header->End);
        Assert.False(BootRecordFormat.SealValid(Header, BootRecordFormat.Text(_window, 1, TextBytes)));
        Assert.Equal("os.net: kernel entered\n", Read(1));
    }

    [Fact]
    public void Memory_that_holds_no_record_is_not_taken_for_one()
    {
        Assert.False(BootRecordFormat.HeaderValid(Header, TextBytes));
        new Span<byte>(_window, 4096).Fill(0xA5);
        Assert.False(BootRecordFormat.HeaderValid(Header, TextBytes));

        BootRecordFormat.Begin(Header, 0, 0x1234, 0, TextBytes);
        Header->BootId ^= 1;
        Assert.False(BootRecordFormat.HeaderValid(Header, TextBytes));
        Header->BootId ^= 1;
        Assert.True(BootRecordFormat.HeaderValid(Header, TextBytes));
        Assert.False(BootRecordFormat.HeaderValid(Header, TextBytes * 2));
    }

    [Fact]
    public void A_sealed_record_checks_until_its_text_changes()
    {
        BootRecordFormat.Begin(Header, 0, 0xFEED, 0, TextBytes);
        Write(0, "boot\n");
        ulong cause = Header->TextEnd;
        Write(0, "os.net: PANIC: unhandled page fault (vector 14, error 0x2)\n  stack:\n");
        byte* text = BootRecordFormat.Text(_window, 0, TextBytes);
        BootRecordFormat.Seal(Header, text, BootEnd.Failed, BootCause.Panic, cause, 1234);

        Assert.True(BootRecordFormat.SealValid(Header, text));
        var line = new byte[BootRecordFormat.CauseLineBytes];
        fixed (byte* l = line)
        {
            int length = BootRecordFormat.CauseLine(Header, text, l);
            Assert.Equal("os.net: PANIC: unhandled page fault (vector 14, error 0x2)", Encoding.ASCII.GetString(line, 0, length));
        }

        // The reset's own lines after the seal are allowed.
        Write(0, "os.net: rebooting\n");
        Assert.True(BootRecordFormat.SealValid(Header, text));

        text[1] ^= 0x20;
        Assert.False(BootRecordFormat.SealValid(Header, text));
        text[1] ^= 0x20;
        Header->Cause = BootCause.Watchdog;
        Assert.False(BootRecordFormat.SealValid(Header, text));
    }

    [Fact]
    public void More_than_the_slack_logged_after_the_seal_unchecks_it()
    {
        BootRecordFormat.Begin(Header, 0, 7, 0, TextBytes);
        Write(0, new string('a', (int)TextBytes));
        byte* text = BootRecordFormat.Text(_window, 0, TextBytes);
        BootRecordFormat.Seal(Header, text, BootEnd.Ended, BootCause.Reboot, 0, 5);
        Write(0, new string('b', (int)BootRecordFormat.SealSlackBytes));
        Assert.True(BootRecordFormat.SealValid(Header, text));
        Write(0, "b");
        Assert.False(BootRecordFormat.SealValid(Header, text));
    }

    [Fact]
    public void The_text_comes_back_oldest_first_across_the_wrap_and_cleaned()
    {
        BootRecordFormat.Begin(Header, 1, 9, 0, TextBytes);
        Write(1, new string('x', (int)TextBytes - 3));
        Write(1, "tail\u0001\n");
        string text = Read(1);
        Assert.Equal((int)TextBytes, text.Length);
        Assert.EndsWith("tail?\n", text, StringComparison.Ordinal);
        Assert.StartsWith("xxx", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_cause_line_the_ring_no_longer_holds_is_not_quoted()
    {
        BootRecordFormat.Begin(Header, 0, 9, 0, TextBytes);
        Write(0, "watchdog: cpu 1 has taken no timer interrupt for 10001 ms\n");
        byte* text = BootRecordFormat.Text(_window, 0, TextBytes);
        BootRecordFormat.Seal(Header, text, BootEnd.Failed, BootCause.Watchdog, 0, 1);
        Write(0, new string('d', (int)TextBytes));
        var line = new byte[BootRecordFormat.CauseLineBytes];
        fixed (byte* l = line)
            Assert.Equal(0, BootRecordFormat.CauseLine(Header, text, l));
    }

    [Fact]
    public void The_window_must_lie_in_one_usable_entry()
    {
        MemmapEntry[] map =
        [
            new() { Base = 0, Length = 0x9F000, Type = MemmapType.Usable },
            new() { Base = 0x100000, Length = 0x7F00000, Type = MemmapType.Usable },
            new() { Base = 0x8000000, Length = 0x1000000, Type = MemmapType.ExecutableAndModules },
        ];
        ulong bytes = BootRecordFormat.WindowBytes(TextBytes);
        Assert.True(BootRecordFormat.InUsableMemory(map, 0x4000000, bytes));
        Assert.False(BootRecordFormat.InUsableMemory(map, 0x8000000 - 4096, bytes));
        Assert.False(BootRecordFormat.InUsableMemory(map, 0x8000000, bytes));
    }
}

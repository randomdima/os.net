using OsNet.Devices;
using OsNet.Drivers.Input;
using OsNet.Drivers.Usb;
using Xunit;

namespace OsNet.Tests;

/// <summary>
/// HID report protocol (Tech-Debt S89): report descriptors parsed per HID 1.11 §6.2.2, and reports read through them into
/// the input sink. The descriptors are the specification's own examples and ones written here item by item in the
/// layouts receivers use; none is copied from a licensed source.
/// </summary>
public sealed class HidReportTests
{
    private sealed class RecordingSink : IInputSink
    {
        public readonly List<string> Events = [];
        public void Key(ushort usage, bool down) => Events.Add($"key {usage:x2} {(down ? "down" : "up")}");
        public void PointerAbsolute(float x, float y) => Events.Add($"abs {x} {y}");
        public void PointerRelative(int dx, int dy) => Events.Add($"rel {dx} {dy}");
        public void Button(PointerButton button, bool down) => Events.Add($"button {button} {(down ? "down" : "up")}");
        public void Wheel(int dx, int dy) => Events.Add($"wheel {dx} {dy}");
    }

    /// <summary>HID 1.11 Appendix E.6: the boot keyboard's report descriptor, with its five LEDs.</summary>
    private static readonly byte[] SpecKeyboard =
    [
        0x05, 0x01, 0x09, 0x06, 0xA1, 0x01,                     // Generic Desktop, Keyboard, Application
        0x05, 0x07, 0x19, 0xE0, 0x29, 0xE7, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x08, 0x81, 0x02, // modifiers
        0x95, 0x01, 0x75, 0x08, 0x81, 0x01,                     // reserved byte
        0x95, 0x05, 0x75, 0x01, 0x05, 0x08, 0x19, 0x01, 0x29, 0x05, 0x91, 0x02, // LEDs
        0x95, 0x01, 0x75, 0x03, 0x91, 0x01,                     // LED padding
        0x95, 0x06, 0x75, 0x08, 0x15, 0x00, 0x25, 0x65, 0x05, 0x07, 0x19, 0x00, 0x29, 0x65, 0x81, 0x00, // six key slots
        0xC0,
    ];

    /// <summary>HID 1.11 Appendix E.10: the boot mouse's report descriptor.</summary>
    private static readonly byte[] SpecMouse =
    [
        0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x09, 0x01, 0xA1, 0x00,
        0x05, 0x09, 0x19, 0x01, 0x29, 0x03, 0x15, 0x00, 0x25, 0x01, 0x95, 0x03, 0x75, 0x01, 0x81, 0x02,
        0x95, 0x01, 0x75, 0x05, 0x81, 0x01,
        0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x02, 0x81, 0x06,
        0xC0, 0xC0,
    ];

    /// <summary>
    /// The layout of a Logitech Unifying receiver's mouse interface: report 2 a mouse with 16 buttons, 12-bit X and Y, wheel
    /// and AC Pan; 3 consumer keys as two 16-bit array slots; 4 system control as a 2-bit array; 8 a vendor report.
    /// </summary>
    private static readonly byte[] UnifyingMouse =
    [
        0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x85, 0x02, 0x09, 0x01, 0xA1, 0x00,
        0x05, 0x09, 0x19, 0x01, 0x29, 0x10, 0x15, 0x00, 0x25, 0x01, 0x95, 0x10, 0x75, 0x01, 0x81, 0x02,
        0x05, 0x01, 0x16, 0x01, 0xF8, 0x26, 0xFF, 0x07, 0x75, 0x0C, 0x95, 0x02, 0x09, 0x30, 0x09, 0x31, 0x81, 0x06,
        0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x01, 0x09, 0x38, 0x81, 0x06,
        0x05, 0x0C, 0x0A, 0x38, 0x02, 0x95, 0x01, 0x81, 0x06,
        0xC0, 0xC0,
        0x05, 0x0C, 0x09, 0x01, 0xA1, 0x01, 0x85, 0x03, 0x75, 0x10, 0x95, 0x02, 0x15, 0x01, 0x26, 0xFF, 0x02,
        0x19, 0x01, 0x2A, 0xFF, 0x02, 0x81, 0x00, 0xC0,
        0x05, 0x01, 0x09, 0x80, 0xA1, 0x01, 0x85, 0x04, 0x75, 0x02, 0x95, 0x01, 0x15, 0x01, 0x25, 0x03,
        0x09, 0x82, 0x09, 0x81, 0x09, 0x83, 0x81, 0x60, 0x75, 0x06, 0x81, 0x03, 0xC0,
        0x06, 0xBC, 0xFF, 0x09, 0x88, 0xA1, 0x01, 0x85, 0x08, 0x19, 0x01, 0x29, 0xFF, 0x15, 0x01, 0x26, 0xFF, 0x00,
        0x75, 0x08, 0x95, 0x01, 0x81, 0x00, 0xC0,
    ];

    /// <summary>
    /// The layout of a generic 2.4 GHz keyboard-and-mouse receiver's second interface: report 1 a mouse with 16-bit motion,
    /// 3 a consumer key slot, 4 system control bits, 6 a bitmap ("n-key rollover") keyboard with its LEDs.
    /// </summary>
    private static readonly byte[] ComboReceiver =
    [
        0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x85, 0x01, 0x09, 0x01, 0xA1, 0x00,
        0x05, 0x09, 0x19, 0x01, 0x29, 0x05, 0x15, 0x00, 0x25, 0x01, 0x95, 0x05, 0x75, 0x01, 0x81, 0x02,
        0x95, 0x01, 0x75, 0x03, 0x81, 0x01,
        0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x16, 0x01, 0x80, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x81, 0x06,
        0x09, 0x38, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x01, 0x81, 0x06,
        0x05, 0x0C, 0x0A, 0x38, 0x02, 0x95, 0x01, 0x81, 0x06,
        0xC0, 0xC0,
        0x05, 0x0C, 0x09, 0x01, 0xA1, 0x01, 0x85, 0x03, 0x15, 0x00, 0x26, 0xFF, 0x03, 0x19, 0x00, 0x2A, 0xFF, 0x03,
        0x75, 0x10, 0x95, 0x01, 0x81, 0x00, 0xC0,
        0x05, 0x01, 0x09, 0x80, 0xA1, 0x01, 0x85, 0x04, 0x15, 0x00, 0x25, 0x01, 0x09, 0x81, 0x09, 0x82, 0x09, 0x83,
        0x75, 0x01, 0x95, 0x03, 0x81, 0x02, 0x95, 0x05, 0x81, 0x01, 0xC0,
        0x05, 0x01, 0x09, 0x06, 0xA1, 0x01, 0x85, 0x06,
        0x05, 0x07, 0x19, 0xE0, 0x29, 0xE7, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x08, 0x81, 0x02,
        0x19, 0x04, 0x29, 0x70, 0x95, 0x6D, 0x81, 0x02,
        0x95, 0x03, 0x81, 0x01,
        0x05, 0x08, 0x19, 0x01, 0x29, 0x05, 0x95, 0x05, 0x91, 0x02,
        0x95, 0x03, 0x91, 0x01,
        0xC0,
    ];

    /// <summary>An absolute pointer as virtual machines' USB tablets describe one: a mouse application with X and Y 0..32767.</summary>
    private static readonly byte[] Tablet =
    [
        0x05, 0x01, 0x09, 0x02, 0xA1, 0x01, 0x09, 0x01, 0xA1, 0x00,
        0x05, 0x09, 0x19, 0x01, 0x29, 0x03, 0x15, 0x00, 0x25, 0x01, 0x95, 0x03, 0x75, 0x01, 0x81, 0x02,
        0x95, 0x01, 0x75, 0x05, 0x81, 0x01,
        0x05, 0x01, 0x09, 0x30, 0x09, 0x31, 0x15, 0x00, 0x26, 0xFF, 0x7F, 0x75, 0x10, 0x95, 0x02, 0x81, 0x02,
        0x09, 0x38, 0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x01, 0x81, 0x06,
        0xC0, 0xC0,
    ];

    private static HidReportDescriptor Parse(byte[] bytes)
    {
        Assert.True(HidReportDescriptor.TryParse(bytes, out HidReportDescriptor descriptor, out string error), error);
        return descriptor;
    }

    private static (HidReportDevice Device, RecordingSink Sink) Device(byte[] bytes)
    {
        var sink = new RecordingSink();
        return (new HidReportDevice(Parse(bytes), sink), sink);
    }

    [Fact]
    public void TheSpecificationsKeyboardHasItsFieldsWhereAppendixBPutsThem()
    {
        HidReportDescriptor descriptor = Parse(SpecKeyboard);
        Assert.False(descriptor.UsesReportIds);
        Assert.Equal([0x01_0006u], descriptor.Applications);
        Assert.Equal(8, descriptor.ReportBytes(HidReportKind.Input, 0));
        Assert.Equal(1, descriptor.ReportBytes(HidReportKind.Output, 0));
        HidField keys = descriptor.Fields[^1];
        Assert.Equal((16, 8, 6, false), (keys.BitOffset, keys.BitSize, keys.Count, keys.IsVariable));
        Assert.Equal(0x07_0004u, keys.ArrayUsage(4));
        Assert.Equal(0u, keys.ArrayUsage(0x66));                     // past the logical maximum: no key
        Assert.Equal(0x07_00E1u, descriptor.Fields[0].Usage(1));
    }

    [Fact]
    public void AReportProtocolKeyboardTypesAsTheBootOneDoes()
    {
        (HidReportDevice keyboard, RecordingSink sink) = Device(SpecKeyboard);
        Assert.Equal(HidRoles.Keyboard, keyboard.Roles);
        keyboard.Report([0, 0, 0x04, 0, 0, 0, 0, 0]);
        keyboard.Report([0x02, 0, 0x04, 0, 0, 0, 0, 0]);
        keyboard.Report([0x02, 0, 0x04, 0x05, 0, 0, 0, 0]);
        keyboard.Report([0x02, 0, 0x01, 0x01, 0x01, 0x01, 0x01, 0x01]);   // rollover: says nothing
        keyboard.Report([0, 0, 0x05, 0, 0, 0, 0, 0]);
        keyboard.Report([0, 0, 0, 0, 0, 0, 0, 0]);
        Assert.Equal(["key 04 down", "key e1 down", "key 05 down", "key e1 up", "key 04 up", "key 05 up"], sink.Events);
    }

    [Fact]
    public void LedsGoInTheOutputReportsBits()
    {
        (HidReportDevice keyboard, _) = Device(SpecKeyboard);
        Assert.True(keyboard.HasLeds);
        var report = new byte[8];
        Assert.Equal(1, keyboard.LedReport(numLock: true, capsLock: true, scrollLock: false, report));
        Assert.Equal(0x03, report[0]);
        Assert.Equal(1, keyboard.LedReport(numLock: false, capsLock: false, scrollLock: true, report));
        Assert.Equal(0x04, report[0]);
    }

    [Fact]
    public void TheSpecificationsMouseMovesBeforeItsButtons()
    {
        (HidReportDevice mouse, RecordingSink sink) = Device(SpecMouse);
        Assert.Equal(HidRoles.Mouse, mouse.Roles);
        Assert.False(mouse.HasLeds);
        mouse.Report([0x01, 5, 0xFE]);
        mouse.Report([0x00, 0, 0]);
        Assert.Equal(["rel 5 -2", "button Left down", "button Left up"], sink.Events);
    }

    [Fact]
    public void AUnifyingLayoutGivesTwelveBitMotionWheelsAndConsumerKeys()
    {
        (HidReportDevice receiver, RecordingSink sink) = Device(UnifyingMouse);
        Assert.Equal(HidRoles.Mouse | HidRoles.ConsumerKeys, receiver.Roles);
        // X 5 and Y -3 packed as two 12-bit values, left button, wheel +1 (up), pan -1 (left).
        receiver.Report([0x02, 0x01, 0x00, 0x05, 0xD0, 0xFF, 0x01, 0xFF]);
        receiver.Report([0x03, 0xE9, 0x00, 0x00, 0x00]);               // Volume Increment
        receiver.Report([0x04, 0x01]);                                  // system control: not taken
        receiver.Report([0x08, 0x42]);                                  // vendor: not taken
        receiver.Report([0x03, 0x00, 0x00, 0x00, 0x00]);
        receiver.Report([0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00]);
        Assert.Equal(["rel 5 -3", "wheel -1 -1", "button Left down", "key 80 down", "key 80 up", "button Left up"], sink.Events);
    }

    [Fact]
    public void AComboReceiversReportsKeepTheirOwnKeys()
    {
        (HidReportDevice receiver, RecordingSink sink) = Device(ComboReceiver);
        Assert.Equal(HidRoles.Keyboard | HidRoles.Mouse | HidRoles.ConsumerKeys, receiver.Roles);
        byte[] keys = new byte[16];
        keys[0] = 0x06;
        keys[2] = 0x01;                                                 // the bitmap's first bit: usage 0x04, A
        receiver.Report(keys);
        receiver.Report([0x03, 0xE2, 0x00]);                            // Mute, from another report: A stays down
        keys[1] = 0x01;                                                 // left Control
        keys[2] = 0;
        keys[15] = 0x10;                                                // bit 108 of the bitmap: usage 0x70, F21
        receiver.Report(keys);
        receiver.Report([0x01, 0x02, 0xFF, 0xFF, 0x10, 0x00, 0x00, 0x01]);   // right button, (-1, 16), pan right
        receiver.Report([0x03, 0x00, 0x00]);
        Assert.Equal(["key 04 down", "key 7f down", "key e0 down", "key 04 up", "key 70 down",
            "rel -1 16", "wheel 1 0", "button Right down", "key 7f up"], sink.Events);
    }

    [Fact]
    public void AComboReceiversLedsCarryTheirReportId()
    {
        (HidReportDevice receiver, _) = Device(ComboReceiver);
        Assert.Equal(6, receiver.LedReportId);
        var report = new byte[4];
        Assert.Equal(2, receiver.LedReport(numLock: false, capsLock: true, scrollLock: false, report));
        Assert.Equal([0x06, 0x02], report[..2]);
    }

    [Fact]
    public void ATabletGivesFractionsOfTheScreenOnlyWhenItMoves()
    {
        (HidReportDevice tablet, RecordingSink sink) = Device(Tablet);
        Assert.Equal(HidRoles.Tablet, tablet.Roles);
        tablet.Report([0x00, 0xFF, 0x7F, 0x00, 0x00, 0x00]);
        tablet.Report([0x01, 0xFF, 0x7F, 0x00, 0x00, 0x00]);
        tablet.Report([0x01, 0xFF, 0x7F, 0x00, 0x00, 0xFF]);
        Assert.Equal(["abs 1 0", "button Left down", "wheel 0 1"], sink.Events);
    }

    /// <summary>
    /// Built here: a usage page given after its usage (taken at the main item), an extended usage, and more controls than
    /// usages (the last repeats, §6.2.2.8).
    /// </summary>
    [Fact]
    public void UsagesTakeThePageOfTheirMainItemAndTheLastRepeats()
    {
        byte[] bytes =
        [
            0x05, 0x0C, 0x09, 0x01, 0xA1, 0x01,                 // Consumer, Consumer Control, Application
            0x06, 0x00, 0xFF, 0x09, 0xE2,                       // a vendor page, then Mute with no page yet
            0x0B, 0x04, 0x00, 0x07, 0x00,                       // extended usage: keyboard page, A
            0x09, 0xE9, 0x05, 0x0C,                             // Volume Increment, then its page
            0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x04, 0x81, 0x02,
            0x95, 0x04, 0x81, 0x03,
            0xC0,
        ];
        HidField field = Parse(bytes).Fields[0];
        Assert.Equal([0x0C_00E2u, 0x07_0004u, 0x0C_00E9u, 0x0C_00E9u], Enumerable.Range(0, 4).Select(field.Usage));
        Assert.Equal(0x0C_0001u, field.Application);

        (HidReportDevice device, RecordingSink sink) = Device(bytes);
        Assert.Equal(HidRoles.Keyboard | HidRoles.ConsumerKeys, device.Roles);
        device.Report([0b0011]);
        Assert.Equal(["key 04 down", "key 7f down"], sink.Events);
    }

    /// <summary>Built here: Push and Pop, a long item, a logical maximum of 255 in two bytes (unsigned), padding.</summary>
    [Fact]
    public void PushPopAndALongItemKeepTheGlobalState()
    {
        byte[] bytes =
        [
            0x05, 0x01, 0x09, 0x02, 0xA1, 0x01,
            0xA4,                                               // Push: Generic Desktop, no size or count
            0x05, 0x09, 0x19, 0x01, 0x29, 0x02, 0x15, 0x00, 0x25, 0x01, 0x75, 0x01, 0x95, 0x02, 0x81, 0x02,
            0xB4,                                               // Pop: Generic Desktop again
            0xFE, 0x02, 0xAA, 0x11, 0x22,                       // a long item, skipped
            0x95, 0x01, 0x75, 0x06, 0x81, 0x03,
            0x09, 0x30, 0x09, 0x31, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x75, 0x08, 0x95, 0x02, 0x81, 0x02,
            0xC0,
        ];
        HidReportDescriptor descriptor = Parse(bytes);
        HidField position = descriptor.Fields[^1];
        Assert.Equal((0x01_0030u, 255L, false, 8), (position.Usage(0), position.LogicalMaximum, position.IsSigned, position.BitOffset));
        Assert.Equal(3, descriptor.ReportBytes(HidReportKind.Input, 0));

        (HidReportDevice device, RecordingSink sink) = Device(bytes);
        Assert.Equal(HidRoles.Tablet, device.Roles);
        device.Report([0x01, 0xFF, 0x00]);
        Assert.Equal(["abs 1 0", "button Left down"], sink.Events);
    }

    /// <summary>Built here: of a delimiter set's alternative usages only the first counts, as Linux takes them.</summary>
    [Fact]
    public void ADelimiterSetGivesItsFirstUsage()
    {
        byte[] bytes =
        [
            0x05, 0x01, 0x09, 0x02, 0xA1, 0x01,
            0xA9, 0x01, 0x09, 0x30, 0x09, 0x32, 0xA9, 0x00,     // X, or Z
            0x09, 0x31,
            0x15, 0x81, 0x25, 0x7F, 0x75, 0x08, 0x95, 0x02, 0x81, 0x06,
            0xC0,
        ];
        HidField motion = Parse(bytes).Fields[0];
        Assert.Equal([0x01_0030u, 0x01_0031u], new[] { motion.Usage(0), motion.Usage(1) });
    }

    [Theory]
    [InlineData(new byte[] { 0x05 }, "runs past the end")]
    [InlineData(new byte[] { 0x05, 0x01, 0x09, 0x02, 0xA1, 0x01 }, "not closed")]
    [InlineData(new byte[] { 0xC0 }, "without a collection")]
    [InlineData(new byte[] { 0x76, 0x01, 0x02 }, "report size 513")]
    [InlineData(new byte[] { 0x85, 0x00 }, "report ID 0")]
    [InlineData(new byte[] { 0x29, 0x05 }, "Usage Maximum without Usage Minimum")]
    [InlineData(new byte[] { 0xB4 }, "Pop without Push")]
    [InlineData(new byte[] { 0xFE, 0x10 }, "long item")]
    public void MalformedDescriptorsAreRefusedWithAReason(byte[] bytes, string reason)
    {
        Assert.False(HidReportDescriptor.TryParse(bytes, out _, out string error));
        Assert.Contains(reason, error);
    }

    [Fact]
    public void VendorOnlyInterfacesHaveNoRole()
    {
        byte[] vendor = [0x06, 0x00, 0xFF, 0x09, 0x01, 0xA1, 0x01, 0x85, 0x10, 0x75, 0x08, 0x95, 0x06, 0x15, 0x00, 0x26, 0xFF, 0x00, 0x09, 0x01, 0x81, 0x00, 0xC0];
        Assert.Equal(HidRoles.None, Device(vendor).Device.Roles);
    }

    [Fact]
    public void BitsAreReadAndWrittenAcrossBytes()
    {
        byte[] data = [0x05, 0xD0, 0xFF];
        Assert.Equal(0x005u, HidReportDescriptor.ReadBits(data, 0, 12));
        Assert.Equal(-3, HidReportDescriptor.SignExtend(HidReportDescriptor.ReadBits(data, 12, 12), 12));
        Assert.Equal(0u, HidReportDescriptor.ReadBits(data, 24, 8));       // past the end
        var written = new byte[3];
        HidReportDescriptor.WriteBits(written, 12, 12, 0xFFD);
        Assert.Equal([0x00, 0xD0, 0xFF], written);
    }

    [Fact]
    public void ConsumerKeysMapToTheirKeyboardPageTwins()
    {
        Assert.Equal(0x7F, HidReportDevice.KeyUsage(0x0C_00E2));
        Assert.Equal(0x81, HidReportDevice.KeyUsage(0x0C_00EA));
        Assert.Equal(0, HidReportDevice.KeyUsage(0x0C_00CD));          // Play/Pause has none
        Assert.Equal(0, HidReportDevice.KeyUsage(0x07_0001));          // ErrorRollOver is not a key
        Assert.Equal(KeyUsages.RightMeta, HidReportDevice.KeyUsage(0x07_00E7));
    }
}

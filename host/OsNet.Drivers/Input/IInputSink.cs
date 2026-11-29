using OsNet.Devices;

namespace OsNet.Drivers.Input
{
    /// <summary>
    /// Where input drivers deliver (Input-Plan.md §3.3): physical keys as USB HID usages, the pointer as an absolute
    /// fraction of the screen or a relative move, buttons and the wheel. The host's input service turns them into
    /// events (modifiers, layout, position) and routes them. Drivers filter their devices' own key repeat.
    /// </summary>
    public interface IInputSink
    {
        void Key(ushort usage, bool down);

        /// <summary>The pointer at (<paramref name="x"/>, <paramref name="y"/>), each 0..1 across the screen.</summary>
        void PointerAbsolute(float x, float y);

        void PointerRelative(int dx, int dy);

        void Button(PointerButton button, bool down);

        /// <summary>Wheel notches, positive right and down.</summary>
        void Wheel(int dx, int dy);
    }
}

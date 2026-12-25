using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace WinPub;

/// <summary>Reads the first connected XInput gamepad. Works while mpv has the focus too.</summary>
// shortcut: XInput only; DualShock and DualSense need Steam Input or DS4Windows, add Windows.Gaming.Input if that hurts
partial class Gamepad
{
    [StructLayout(LayoutKind.Sequential)]
    struct XState
    {
        public uint Packet;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short LeftX, LeftY, RightX, RightY;
    }

    static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(16), Slow = TimeSpan.FromSeconds(1);

    readonly DispatcherTimer timer = new(DispatcherPriority.Input) { Interval = Slow };
    readonly PadRepeat repeat = new();
    int slot = -1;

    public bool Connected => slot >= 0;
    public event Action<Pad>? Pressed, Released;
    public event Action? Changed;

    public void Start()
    {
        timer.Tick += (_, _) => Poll();
        timer.Start();
        Poll();
    }

    void Poll()
    {
        XState state = default;
        if (slot < 0 || XInputGetState(slot, out state) != 0)
        {
            // Asking about empty slots is slow, so it happens once a second.
            var found = -1;
            for (var i = 0; i < 4 && found < 0; i++)
                if (XInputGetState(i, out state) == 0) found = i;
            if (found != slot)
            {
                slot = found;
                timer.Interval = Connected ? Fast : Slow;
                Changed?.Invoke();
            }
            if (!Connected) state = default;
        }
        var pressed = repeat.Update(PadRepeat.Read(state.Buttons, state.LeftTrigger, state.RightTrigger, state.LeftX, state.LeftY), Environment.TickCount64);
        if (pressed != Pad.None) Pressed?.Invoke(pressed);
        if (repeat.Released != Pad.None) Released?.Invoke(repeat.Released);
    }

    [LibraryImport("xinput1_4.dll")]
    private static partial int XInputGetState(int index, out XState state);
}

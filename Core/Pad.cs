namespace WinPub;

[Flags]
public enum Pad
{
    None = 0, Up = 1, Down = 2, Left = 4, Right = 8, Start = 0x10, Back = 0x20,
    LB = 0x100, RB = 0x200, A = 0x1000, B = 0x2000, X = 0x4000, Y = 0x8000,
    LT = 0x10000, RT = 0x20000,
}

/// <summary>Turns held buttons into presses. Directions and bumpers repeat while held.</summary>
public class PadRepeat
{
    const Pad Repeating = Pad.Up | Pad.Down | Pad.Left | Pad.Right | Pad.LB | Pad.RB;
    const int Delay = 400, Interval = 110;
    const int DeadZone = 16000, TriggerZone = 100;

    Pad held;

    /// <summary>What the last update let go of.</summary>
    public Pad Released { get; private set; }

    long next;

    public Pad Update(Pad now, long milliseconds)
    {
        var pressed = now & ~held;
        Released = held & ~now;
        if (now != held)
        {
            held = now;
            next = milliseconds + Delay;
            return pressed;
        }
        if (milliseconds < next) return Pad.None;
        next = milliseconds + Interval;
        return now & Repeating;
    }

    public static Pad Read(ushort buttons, byte leftTrigger, byte rightTrigger, short x, short y)
    {
        var pad = (Pad)(buttons & 0xF33F);
        if (leftTrigger > TriggerZone) pad |= Pad.LT;
        if (rightTrigger > TriggerZone) pad |= Pad.RT;
        // Only the stronger axis counts, so that a slanted stick does not move twice.
        if (Math.Abs((int)x) > Math.Abs((int)y)) pad |= x > DeadZone ? Pad.Right : x < -DeadZone ? Pad.Left : 0;
        else pad |= y > DeadZone ? Pad.Up : y < -DeadZone ? Pad.Down : 0;
        return pad;
    }
}

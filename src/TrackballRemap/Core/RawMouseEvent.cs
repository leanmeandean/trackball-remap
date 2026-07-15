using System;

namespace TrackballRemap.Core;

/// <summary>
/// The kinds of low-level mouse events we correlate between the Raw Input
/// stream (which knows WHICH device) and the low-level hook (which can BLOCK).
/// </summary>
public enum HookEventKind
{
    Move = 0,
    LeftDown, LeftUp,
    RightDown, RightUp,
    MiddleDown, MiddleUp,
    X1Down, X1Up,
    X2Down, X2Up,
    Wheel, HWheel,
    Count // sentinel
}

/// <summary>A parsed raw-input mouse packet.</summary>
public readonly struct RawMouseEvent
{
    public readonly IntPtr Device;      // IntPtr.Zero => injected by software
    public readonly int Dx;
    public readonly int Dy;
    public readonly ushort ButtonFlags; // RI_MOUSE_* flags
    public readonly short WheelDelta;   // signed, for RI_MOUSE_WHEEL / HWHEEL
    public readonly bool IsAbsolute;
    public readonly bool IsVirtualDesktop;
    public readonly uint ExtraInfo;     // dwExtraInfo of injected events (our signature marker)

    public RawMouseEvent(IntPtr device, int dx, int dy, ushort buttonFlags, short wheelDelta,
        bool isAbsolute, bool isVirtualDesktop, uint extraInfo)
    {
        Device = device;
        Dx = dx;
        Dy = dy;
        ButtonFlags = buttonFlags;
        WheelDelta = wheelDelta;
        IsAbsolute = isAbsolute;
        IsVirtualDesktop = isVirtualDesktop;
        ExtraInfo = extraInfo;
    }
}

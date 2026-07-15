using System;
using System.Runtime.InteropServices;

namespace TrackballRemap.Interop;

/// <summary>
/// P/Invoke surface for the Interception kernel driver's user-mode library
/// (interception.dll, expected next to the exe). Only loaded when the driver
/// backend is available; every call site guards for absence.
/// See https://github.com/oblitum/Interception (v1.0.1 ABI).
/// </summary>
public static class InterceptionNative
{
    public const string Dll = "interception.dll";

    // Device numbering: keyboards 1..10, mice 11..20.
    public const int MaxKeyboard = 10;
    public const int MaxMouse = 10;
    public const int MaxDevice = MaxKeyboard + MaxMouse;
    public static int KeyboardDevice(int index) => index + 1;
    public static int MouseDevice(int index) => MaxKeyboard + index + 1;

    // ---- key stroke state ----
    public const ushort KEY_DOWN = 0x00;
    public const ushort KEY_UP = 0x01;
    public const ushort KEY_E0 = 0x02;
    public const ushort KEY_E1 = 0x04;

    // ---- mouse stroke state (same bit meanings as RI_MOUSE_*) ----
    public const ushort MOUSE_LEFT_BUTTON_DOWN = 0x001;
    public const ushort MOUSE_LEFT_BUTTON_UP = 0x002;
    public const ushort MOUSE_RIGHT_BUTTON_DOWN = 0x004;
    public const ushort MOUSE_RIGHT_BUTTON_UP = 0x008;
    public const ushort MOUSE_MIDDLE_BUTTON_DOWN = 0x010;
    public const ushort MOUSE_MIDDLE_BUTTON_UP = 0x020;
    public const ushort MOUSE_BUTTON_4_DOWN = 0x040;
    public const ushort MOUSE_BUTTON_4_UP = 0x080;
    public const ushort MOUSE_BUTTON_5_DOWN = 0x100;
    public const ushort MOUSE_BUTTON_5_UP = 0x200;
    public const ushort MOUSE_WHEEL = 0x400;
    public const ushort MOUSE_HWHEEL = 0x800;

    // ---- mouse stroke flags ----
    public const ushort MOUSE_MOVE_RELATIVE = 0x000;
    public const ushort MOUSE_MOVE_ABSOLUTE = 0x001;
    public const ushort MOUSE_VIRTUAL_DESKTOP = 0x002;

    // ---- filters ----
    public const ushort FILTER_KEY_NONE = 0x0000;
    public const ushort FILTER_KEY_ALL = 0xFFFF;
    public const ushort FILTER_MOUSE_NONE = 0x0000;
    public const ushort FILTER_MOUSE_ALL = 0xFFFF;

    [StructLayout(LayoutKind.Sequential)]
    public struct MouseStroke
    {
        public ushort state;
        public ushort flags;
        public short rolling;
        public int x;
        public int y;
        public uint information;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KeyStroke
    {
        public ushort code;
        public ushort state;
        public uint information;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int Predicate(int device);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr interception_create_context();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void interception_destroy_context(IntPtr context);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void interception_set_filter(IntPtr context, Predicate predicate, ushort filter);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int interception_wait_with_timeout(IntPtr context, uint milliseconds);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int interception_send(IntPtr context, int device, ref MouseStroke stroke, uint nstroke);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "interception_send")]
    public static extern int interception_send_key(IntPtr context, int device, ref KeyStroke stroke, uint nstroke);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int interception_receive(IntPtr context, int device, ref MouseStroke stroke, uint nstroke);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl, EntryPoint = "interception_receive")]
    public static extern int interception_receive_key(IntPtr context, int device, ref KeyStroke stroke, uint nstroke);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint interception_get_hardware_id(IntPtr context, int device, IntPtr buffer, uint bufferSize);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int interception_is_mouse(int device);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern int interception_is_keyboard(int device);
}

using System;
using System.Runtime.InteropServices;

namespace TrackballRemap.Interop;

/// <summary>
/// P/Invoke surface for ViGEmClient.dll (virtual gamepad client for the
/// ViGEmBus kernel driver, https://github.com/nefarius/ViGEmBus).
/// The dll ships next to the exe; all call sites guard for absence.
/// </summary>
public static class VigemNative
{
    public const string Dll = "ViGEmClient.dll";

    public const uint VIGEM_ERROR_NONE = 0x20000000;

    /// <summary>XINPUT_GAMEPAD-compatible report.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct XUSB_REPORT
    {
        public ushort wButtons;
        public byte bLeftTrigger;
        public byte bRightTrigger;
        public short sThumbLX;
        public short sThumbLY;
        public short sThumbRX;
        public short sThumbRY;
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr vigem_alloc();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vigem_free(IntPtr client);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint vigem_connect(IntPtr client);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vigem_disconnect(IntPtr client);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern IntPtr vigem_target_x360_alloc();

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern void vigem_target_free(IntPtr target);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint vigem_target_add(IntPtr client, IntPtr target);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint vigem_target_remove(IntPtr client, IntPtr target);

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)]
    public static extern uint vigem_target_x360_update(IntPtr client, IntPtr target, XUSB_REPORT report);
}

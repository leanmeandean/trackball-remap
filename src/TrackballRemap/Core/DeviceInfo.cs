using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using static TrackballRemap.Interop.NativeMethods;

namespace TrackballRemap.Core;

/// <summary>One physical pointing device as seen by Raw Input.</summary>
public sealed class DeviceInfo
{
    public IntPtr Handle { get; init; }
    /// <summary>Stable interface path, e.g. \\?\HID#VID_047D&amp;PID_1022#7&amp;2d3...  Survives replug/reboot.</summary>
    public string Path { get; init; } = "";
    public string FriendlyName { get; init; } = "Unknown pointing device";

    public override string ToString() => FriendlyName;
}

public static class DeviceEnumerator
{
    /// <summary>Enumerate all raw-input mice currently attached.</summary>
    public static List<DeviceInfo> EnumerateMice()
    {
        var result = new List<DeviceInfo>();
        uint count = 0;
        uint listItemSize = (uint)Marshal.SizeOf<RAWINPUTDEVICELIST>();
        if (GetRawInputDeviceList(IntPtr.Zero, ref count, listItemSize) != 0 || count == 0)
            return result;

        IntPtr buffer = Marshal.AllocHGlobal((int)(count * listItemSize));
        try
        {
            uint got = GetRawInputDeviceList(buffer, ref count, listItemSize);
            if (got == uint.MaxValue) return result;

            for (int i = 0; i < got; i++)
            {
                var item = Marshal.PtrToStructure<RAWINPUTDEVICELIST>(buffer + i * (int)listItemSize);
                if (item.dwType != RIM_TYPEMOUSE) continue;

                string path = GetDevicePath(item.hDevice);
                if (string.IsNullOrEmpty(path)) continue;
                // Skip Remote Desktop virtual mouse
                if (path.Contains("RDP_MOU", StringComparison.OrdinalIgnoreCase)) continue;

                result.Add(new DeviceInfo
                {
                    Handle = item.hDevice,
                    Path = path,
                    FriendlyName = ResolveFriendlyName(path),
                });
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        return result;
    }

    public static string GetDevicePath(IntPtr hDevice)
    {
        uint size = 0;
        GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, IntPtr.Zero, ref size);
        if (size == 0) return "";
        IntPtr data = Marshal.AllocHGlobal((int)size * sizeof(char));
        try
        {
            uint got = GetRawInputDeviceInfo(hDevice, RIDI_DEVICENAME, data, ref size);
            if (got == uint.MaxValue) return "";
            return Marshal.PtrToStringUni(data) ?? "";
        }
        finally
        {
            Marshal.FreeHGlobal(data);
        }
    }

    /// <summary>
    /// Turn a raw device path like
    ///   \\?\HID#VID_047D&amp;PID_1022&amp;MI_00#7&amp;abc123&amp;0&amp;0000#{guid}
    /// into a human-readable name via the registry (DeviceDesc), with a VID/PID fallback.
    /// </summary>
    public static string ResolveFriendlyName(string devicePath)
    {
        try
        {
            string p = devicePath;
            if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) p = p[4..];
            // strip trailing #{interface-guid}
            int guidIdx = p.LastIndexOf("#{", StringComparison.Ordinal);
            if (guidIdx >= 0) p = p[..guidIdx];
            string[] parts = p.Split('#');
            if (parts.Length >= 3)
            {
                string regPath = $@"SYSTEM\CurrentControlSet\Enum\{parts[0]}\{parts[1]}\{parts[2]}";
                using RegistryKey? key = Registry.LocalMachine.OpenSubKey(regPath);
                if (key?.GetValue("DeviceDesc") is string desc && desc.Length > 0)
                {
                    int semi = desc.LastIndexOf(';');
                    return semi >= 0 ? desc[(semi + 1)..] : desc;
                }
            }
        }
        catch
        {
            // fall through to VID/PID fallback
        }

        int vid = devicePath.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
        int pid = devicePath.IndexOf("PID_", StringComparison.OrdinalIgnoreCase);
        if (vid >= 0 && pid >= 0 && vid + 8 <= devicePath.Length && pid + 8 <= devicePath.Length)
            return $"Mouse ({devicePath.Substring(vid, 8)} {devicePath.Substring(pid, 8)})";
        return "Pointing device";
    }
}

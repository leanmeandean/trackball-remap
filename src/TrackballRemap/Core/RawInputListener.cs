using System;
using System.Runtime.InteropServices;
using System.Threading;
using static TrackballRemap.Interop.NativeMethods;

namespace TrackballRemap.Core;

/// <summary>
/// Dedicated thread hosting a message-only window that receives WM_INPUT
/// (raw mouse data with per-device handles) and WM_INPUT_DEVICE_CHANGE
/// (hot-plug notifications).
/// </summary>
public sealed class RawInputListener : IDisposable
{
    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hwnd;
    private WndProc? _wndProcKeepAlive; // prevent GC of the delegate
    private readonly ManualResetEventSlim _ready = new(false);
    private volatile bool _running;

    /// <summary>Fired on the listener thread for every raw mouse packet.</summary>
    public event Action<RawMouseEvent>? RawEvent;

    /// <summary>Fired on the listener thread when a device arrives or is removed.</summary>
    public event Action? DevicesChanged;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(ThreadMain)
        {
            Name = "RawInputListener",
            IsBackground = true,
            Priority = ThreadPriority.Highest,
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(3000);
    }

    private void ThreadMain()
    {
        _threadId = GetCurrentThreadId();
        _wndProcKeepAlive = WindowProc;

        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = _wndProcKeepAlive,
            hInstance = GetModuleHandle(null),
            lpszClassName = "TrackballRemapRawInput_" + Environment.ProcessId,
        };
        RegisterClassEx(ref wc);

        _hwnd = CreateWindowEx(0, wc.lpszClassName, "", 0, 0, 0, 0, 0,
            HWND_MESSAGE, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

        var rid = new RAWINPUTDEVICE[]
        {
            new()
            {
                UsagePage = HID_USAGE_PAGE_GENERIC,
                Usage = HID_USAGE_GENERIC_MOUSE,
                Flags = RIDEV_INPUTSINK | RIDEV_DEVNOTIFY,
                Target = _hwnd,
            }
        };
        RegisterRawInputDevices(rid, (uint)rid.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());

        _ready.Set();

        while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_INPUT:
                HandleInput(lParam);
                return IntPtr.Zero;
            case WM_INPUT_DEVICE_CHANGE:
                DevicesChanged?.Invoke();
                return IntPtr.Zero;
        }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void HandleInput(IntPtr hRawInput)
    {
        uint size = 0;
        GetRawInputData(hRawInput, RID_INPUT, IntPtr.Zero, ref size, RAWINPUTHEADER_SIZE_X64);
        if (size == 0 || size > 1024) return;

        Span<byte> buffer = stackalloc byte[(int)size];
        unsafe
        {
            fixed (byte* p = buffer)
            {
                uint got = GetRawInputData(hRawInput, RID_INPUT, (IntPtr)p, ref size, RAWINPUTHEADER_SIZE_X64);
                if (got == uint.MaxValue || got < RAWINPUTHEADER_SIZE_X64) return;

                uint dwType = *(uint*)p;
                if (dwType != RIM_TYPEMOUSE) return;

                IntPtr hDevice = *(IntPtr*)(p + 8);
                byte* m = p + RAWINPUTHEADER_SIZE_X64; // RAWMOUSE block
                ushort usFlags = *(ushort*)(m + 0);
                ushort buttonFlags = *(ushort*)(m + 4);
                ushort buttonData = *(ushort*)(m + 6);
                int dx = *(int*)(m + 12);
                int dy = *(int*)(m + 16);
                uint extraInfo = *(uint*)(m + 20);

                bool isAbsolute = (usFlags & MOUSE_MOVE_ABSOLUTE) != 0;
                bool isVirtualDesktop = (usFlags & MOUSE_VIRTUAL_DESKTOP) != 0;
                short wheel = 0;
                if ((buttonFlags & (RI_MOUSE_WHEEL | RI_MOUSE_HWHEEL)) != 0)
                    wheel = unchecked((short)buttonData);

                RawEvent?.Invoke(new RawMouseEvent(hDevice, dx, dy, buttonFlags, wheel,
                    isAbsolute, isVirtualDesktop, extraInfo));
            }
        }
    }

    public void Dispose()
    {
        if (!_running) return;
        _running = false;
        if (_threadId != 0)
            PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(2000);
        _ready.Dispose();
    }
}

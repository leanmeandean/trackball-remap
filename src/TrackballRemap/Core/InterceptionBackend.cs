using System;
using System.Runtime.InteropServices;
using System.Threading;
using static TrackballRemap.Interop.InterceptionNative;
using static TrackballRemap.Interop.NativeMethods;

namespace TrackballRemap.Core;

/// <summary>
/// Kernel-driver input backend (Interception, https://github.com/oblitum/Interception).
///
/// When active, EVERY mouse event passes through this filter before Windows —
/// or any game reading Raw Input — can see it. Remapped devices are consumed
/// (or selectively rewritten) here, which is what makes blocking work inside
/// games like Overwatch. Keyboard events are forwarded untouched, but we track
/// the most recent physical keyboard so remapped keys can be injected at
/// driver level too — indistinguishable from real key presses.
///
/// Construction throws if interception.dll or the driver is unavailable;
/// callers fall back to the user-mode hook backend.
/// </summary>
public sealed class InterceptionBackend : IDisposable
{
    /// <summary>Process one hardware mouse stroke. Return true to forward (stroke may be modified), false to consume.</summary>
    public delegate bool MouseStrokeHandler(string hardwareId, ref MouseStroke stroke);

    private readonly MouseStrokeHandler _handler;
    private readonly IntPtr _context;
    private Thread? _thread;
    private volatile bool _running;

    // Keep predicate delegates alive for the native side.
    private readonly Predicate _isMouse = interception_is_mouse;
    private readonly Predicate _isKeyboard = interception_is_keyboard;

    // Cached hardware ids by device number (1..20); device slots are stable per session.
    private readonly string?[] _hardwareIds = new string?[MaxDevice + 1];

    private volatile int _lastKeyboardDevice = 1; // INTERCEPTION_KEYBOARD(0)

    public InterceptionBackend(MouseStrokeHandler handler)
    {
        _handler = handler;
        try
        {
            _context = interception_create_context();
        }
        catch (DllNotFoundException)
        {
            throw new InvalidOperationException("interception.dll not found next to the exe.");
        }
        if (_context == IntPtr.Zero)
            throw new InvalidOperationException("Interception driver not installed (context creation failed).");
    }

    public void Start()
    {
        if (_running) return;
        _running = true;

        // Mice: we need every event. Keyboards: pass-through tap purely to
        // learn a real keyboard device for driver-level key injection.
        interception_set_filter(_context, _isMouse, FILTER_MOUSE_ALL);
        interception_set_filter(_context, _isKeyboard, FILTER_KEY_ALL);

        _thread = new Thread(Loop)
        {
            Name = "InterceptionBackend",
            IsBackground = true,
            Priority = ThreadPriority.Highest,
        };
        _thread.Start();
    }

    private void Loop()
    {
        var mouseStroke = new MouseStroke();
        var keyStroke = new KeyStroke();

        while (_running)
        {
            int device = interception_wait_with_timeout(_context, 500);
            if (device <= 0 || device > MaxDevice) continue;

            if (interception_is_keyboard(device) != 0)
            {
                while (interception_receive_key(_context, device, ref keyStroke, 1) > 0)
                {
                    _lastKeyboardDevice = device;
                    interception_send_key(_context, device, ref keyStroke, 1); // forward untouched
                    if (!_running) break;
                }
                continue;
            }

            while (interception_receive(_context, device, ref mouseStroke, 1) > 0)
            {
                bool forward;
                try
                {
                    forward = _handler(GetHardwareId(device), ref mouseStroke);
                }
                catch
                {
                    forward = true; // never eat input on an internal error
                }
                if (forward)
                    interception_send(_context, device, ref mouseStroke, 1);
                if (!_running) break;
            }
        }
    }

    private string GetHardwareId(int device)
    {
        string? cached = _hardwareIds[device];
        if (cached != null) return cached;

        string id = "";
        IntPtr buffer = Marshal.AllocHGlobal(1024);
        try
        {
            uint len = interception_get_hardware_id(_context, device, buffer, 1024);
            if (len > 0)
                id = Marshal.PtrToStringUni(buffer, (int)Math.Min(len / 2, 511))?.TrimEnd('\0') ?? "";
        }
        catch
        {
            // leave empty
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
        _hardwareIds[device] = id;
        return id;
    }

    /// <summary>
    /// Inject a key at driver level through the last-seen physical keyboard.
    /// Returns false if injection failed (caller falls back to SendInput).
    /// </summary>
    public bool SendKey(ushort vk, bool down)
    {
        ushort scan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
        if (scan == 0) return false;

        ushort state = down ? KEY_DOWN : KEY_UP;
        if (KeyInjector.IsExtendedVk(vk)) state |= KEY_E0;

        var stroke = new KeyStroke { code = scan, state = state, information = 0 };
        return interception_send_key(_context, _lastKeyboardDevice, ref stroke, 1) > 0;
    }

    public void Dispose()
    {
        if (!_running && _context == IntPtr.Zero) return;
        _running = false;
        _thread?.Join(1500);
        if (_context != IntPtr.Zero)
        {
            try
            {
                interception_set_filter(_context, _isMouse, FILTER_MOUSE_NONE);
                interception_set_filter(_context, _isKeyboard, FILTER_KEY_NONE);
                interception_destroy_context(_context);
            }
            catch
            {
                // process teardown — driver stops filtering when handles close
            }
        }
    }
}

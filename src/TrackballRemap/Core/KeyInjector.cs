using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using static TrackballRemap.Interop.NativeMethods;

namespace TrackballRemap.Core;

/// <summary>
/// Injects keyboard input via SendInput using hardware scan codes
/// (KEYEVENTF_SCANCODE) so DirectInput/raw-input games accept it.
/// Reference-counts presses so two mappings can share a key safely.
/// </summary>
public sealed class KeyInjector : IDisposable
{
    private static readonly int InputSize = Marshal.SizeOf<INPUT>();

    // VKs that need the extended-key flag with their scan code.
    private static readonly HashSet<ushort> ExtendedVks = new()
    {
        0x21, 0x22, 0x23, 0x24, // PgUp PgDn End Home
        0x25, 0x26, 0x27, 0x28, // Left Up Right Down
        0x2D, 0x2E,             // Insert Delete
        0x5B, 0x5C,             // LWin RWin
        0x6F,                   // Numpad divide
        0x90,                   // NumLock
        0xA3, 0xA5,             // RCtrl RAlt
    };

    public static bool IsExtendedVk(ushort vk) => ExtendedVks.Contains(vk);

    /// <summary>
    /// Optional external key sender (e.g. driver-level injection). Returns
    /// true when it handled the event; false falls back to SendInput.
    /// </summary>
    public Func<ushort, bool, bool>? ExternalKeySender { get; set; }

    private readonly object _lock = new();
    private readonly Dictionary<ushort, int> _pressCounts = new();

    // Delayed key-up queue for taps.
    private readonly ConcurrentQueue<(ushort vk, long dueMs)> _pendingUps = new();
    private readonly Timer _tapTimer;
    private bool _disposed;

    public KeyInjector()
    {
        _tapTimer = new Timer(ProcessPendingUps, null, 10, 10);
    }

    /// <summary>Press and hold (ref-counted).</summary>
    public void Press(ushort vk)
    {
        if (vk == 0) return;
        lock (_lock)
        {
            _pressCounts.TryGetValue(vk, out int n);
            _pressCounts[vk] = n + 1;
            if (n == 0) Send(vk, down: true);
        }
    }

    /// <summary>Release one hold (ref-counted).</summary>
    public void Release(ushort vk)
    {
        if (vk == 0) return;
        lock (_lock)
        {
            if (!_pressCounts.TryGetValue(vk, out int n) || n <= 0) return;
            n--;
            if (n == 0)
            {
                _pressCounts.Remove(vk);
                Send(vk, down: false);
            }
            else
            {
                _pressCounts[vk] = n;
            }
        }
    }

    /// <summary>Quick tap: down now, up after holdMs.</summary>
    public void Tap(ushort vk, int holdMs = 25)
    {
        if (vk == 0) return;
        Press(vk);
        _pendingUps.Enqueue((vk, Environment.TickCount64 + holdMs));
    }

    private void ProcessPendingUps(object? _)
    {
        long now = Environment.TickCount64;
        int count = _pendingUps.Count;
        for (int i = 0; i < count; i++)
        {
            if (!_pendingUps.TryDequeue(out var item)) break;
            if (item.dueMs <= now) Release(item.vk);
            else _pendingUps.Enqueue(item); // not due yet, recycle
        }
    }

    /// <summary>Release everything we are holding (used when disabling remaps).</summary>
    public void ReleaseAll()
    {
        lock (_lock)
        {
            foreach (var vk in _pressCounts.Keys)
                Send(vk, down: false);
            _pressCounts.Clear();
        }
        while (_pendingUps.TryDequeue(out _)) { }
    }

    // MOUSEEVENTF flags for re-injected cursor movement.
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;

    /// <summary>
    /// Re-inject cursor movement on behalf of a NON-blocked device while
    /// exclusive movement capture is active (the hook swallows all hardware
    /// moves; this puts the allowed ones back). Tagged with our signature so
    /// neither the hook nor the raw listener processes it again.
    /// </summary>
    public void InjectMouseMove(int dx, int dy, bool absolute, bool virtualDesk)
    {
        uint flags = MOUSEEVENTF_MOVE;
        if (absolute)
        {
            flags |= MOUSEEVENTF_ABSOLUTE;
            if (virtualDesk) flags |= MOUSEEVENTF_VIRTUALDESK;
        }
        var input = new INPUT
        {
            type = 0, // INPUT_MOUSE
            U = new INPUTUNION
            {
                mi = new MOUSEINPUT
                {
                    dx = dx,
                    dy = dy,
                    mouseData = 0,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = InjectionSignature,
                }
            }
        };
        SendInput(1, new[] { input }, InputSize);
    }

    private void Send(ushort vk, bool down)
    {
        var external = ExternalKeySender;
        if (external != null)
        {
            try
            {
                if (external(vk, down)) return;
            }
            catch
            {
                // fall through to SendInput
            }
        }

        ushort scan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
        uint flags = down ? 0u : KEYEVENTF_KEYUP;
        if (scan != 0)
        {
            flags |= KEYEVENTF_SCANCODE;
            if (ExtendedVks.Contains(vk)) flags |= KEYEVENTF_EXTENDEDKEY;
        }

        var input = new INPUT
        {
            type = INPUT_KEYBOARD,
            U = new INPUTUNION
            {
                ki = new KEYBDINPUT
                {
                    wVk = scan != 0 ? (ushort)0 : vk, // scan-code mode ignores wVk
                    wScan = scan,
                    dwFlags = flags,
                    time = 0,
                    dwExtraInfo = InjectionSignature,
                }
            }
        };
        SendInput(1, new[] { input }, InputSize);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tapTimer.Dispose();
        ReleaseAll();
    }
}

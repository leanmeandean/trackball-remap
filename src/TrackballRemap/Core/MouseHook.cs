using System;
using System.Threading;
using static TrackballRemap.Interop.NativeMethods;

namespace TrackballRemap.Core;

/// <summary>
/// Low-level mouse hook (WH_MOUSE_LL) on a dedicated high-priority thread.
/// For every hardware event it asks the correlator which device produced it
/// and a decision callback whether to swallow it.
/// </summary>
public sealed class MouseHook : IDisposable
{
    private readonly EventCorrelator _correlator;
    /// <summary>(device, kind) => true to block. Must be fast and lock-free.</summary>
    private readonly Func<IntPtr, HookEventKind, bool> _shouldBlock;

    private Thread? _thread;
    private uint _threadId;
    private IntPtr _hook;
    private LowLevelMouseProc? _procKeepAlive;
    private volatile bool _running;
    private volatile bool _enabled = true;

    public MouseHook(EventCorrelator correlator, Func<IntPtr, HookEventKind, bool> shouldBlock)
    {
        _correlator = correlator;
        _shouldBlock = shouldBlock;
    }

    /// <summary>Master switch: when false, everything passes through untouched.</summary>
    public bool Enabled
    {
        get => _enabled;
        set => _enabled = value;
    }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(ThreadMain)
        {
            Name = "MouseHook",
            IsBackground = true,
            Priority = ThreadPriority.Highest,
        };
        _thread.Start();
    }

    private void ThreadMain()
    {
        _threadId = GetCurrentThreadId();
        _procKeepAlive = HookProc;
        _hook = SetWindowsHookEx(WH_MOUSE_LL, _procKeepAlive, GetModuleHandle(null), 0);

        while (GetMessage(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessage(ref msg);
        }

        if (_hook != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
    }

    private IntPtr HookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || !_enabled)
            return CallNextHookEx(_hook, nCode, wParam, lParam);

        unsafe
        {
            var info = (MSLLHOOKSTRUCT*)lParam;
            HookEventKind? kind = Classify((int)wParam, info->mouseData);
            if (kind is null)
                return CallNextHookEx(_hook, nCode, wParam, lParam);

            bool injected = (info->flags & (LLMHF_INJECTED | LLMHF_LOWER_IL_INJECTED)) != 0;

            if (kind.Value == HookEventKind.Move)
            {
                // Movement is NOT correlated per-device (that race is what let
                // blocked trackballs leak cursor motion). Instead: while
                // exclusive capture is on, ALL hardware moves are swallowed and
                // the engine re-injects moves for allowed devices (those carry
                // the injected flag, so they pass here).
                if (!injected && _shouldBlock(IntPtr.Zero, HookEventKind.Move))
                    return (IntPtr)1; // swallow
                return CallNextHookEx(_hook, nCode, wParam, lParam);
            }

            if (injected)
            {
                // Injected button/wheel events also appear in the raw stream
                // with a null device handle; consume to keep the FIFOs aligned.
                // Never block.
                _correlator.ConsumeInjected(kind.Value);
                return CallNextHookEx(_hook, nCode, wParam, lParam);
            }

            IntPtr? device = _correlator.Match(kind.Value);
            if (device is not null && device.Value != IntPtr.Zero &&
                _shouldBlock(device.Value, kind.Value))
            {
                return (IntPtr)1; // swallow
            }
        }
        return CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    private static HookEventKind? Classify(int msg, uint mouseData)
    {
        switch (msg)
        {
            case WM_MOUSEMOVE: return HookEventKind.Move;
            case WM_LBUTTONDOWN: return HookEventKind.LeftDown;
            case WM_LBUTTONUP: return HookEventKind.LeftUp;
            case WM_RBUTTONDOWN: return HookEventKind.RightDown;
            case WM_RBUTTONUP: return HookEventKind.RightUp;
            case WM_MBUTTONDOWN: return HookEventKind.MiddleDown;
            case WM_MBUTTONUP: return HookEventKind.MiddleUp;
            case WM_MOUSEWHEEL: return HookEventKind.Wheel;
            case WM_MOUSEHWHEEL: return HookEventKind.HWheel;
            case WM_XBUTTONDOWN:
                return (mouseData >> 16) == 1 ? HookEventKind.X1Down : HookEventKind.X2Down;
            case WM_XBUTTONUP:
                return (mouseData >> 16) == 1 ? HookEventKind.X1Up : HookEventKind.X2Up;
            default:
                return null;
        }
    }

    public void Dispose()
    {
        if (!_running) return;
        _running = false;
        if (_threadId != 0)
            PostThreadMessage(_threadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(2000);
    }
}

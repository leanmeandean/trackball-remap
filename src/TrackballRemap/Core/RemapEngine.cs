using System;
using System.Collections.Generic;
using System.Threading;
using TrackballRemap.Config;
using static TrackballRemap.Interop.NativeMethods;

namespace TrackballRemap.Core;

/// <summary>Live activity sample for the UI (device identification / meters).</summary>
public sealed record ActivitySample(string DevicePath, int Dx, int Dy, bool Button);

/// <summary>
/// Orchestrates everything: raw input listener, hook, correlator, per-device
/// layered configurations, movement engines and button/layer bindings.
///
/// Movement blocking model (v0.2): whenever ANY enabled device's active layer
/// wants its pointer blocked, the hook swallows ALL hardware cursor movement
/// ("exclusive capture") and this engine re-injects movement for the devices
/// that are allowed to keep their cursor. This makes blocking absolute — no
/// per-event correlation races. Buttons/wheel still use per-kind FIFO
/// correlation (reliable: distinct kinds, low rates).
/// </summary>
public sealed class RemapEngine : IDisposable
{
    private sealed class LayerRuntime
    {
        public required LayerConfig Config;
        // Pre-resolved binding per control.
        public readonly BindingAction[] Actions = new BindingAction[16];
        public readonly ushort[] Vks = new ushort[16];
        public readonly int[] Targets = new int[16];
    }

    private sealed class DeviceRuntime
    {
        public required DeviceInfo Info;
        public required DeviceProfile Profile;
        public required MovementEngine Movement;
        public LayerRuntime[] Layers = Array.Empty<LayerRuntime>();
        public volatile int ActiveLayer;
        public bool RemapActive; // master && device enabled

        // Layer-shift hold state.
        public MouseControl? ShiftControl;
        public int LayerBeforeShift;

        // Which VK each physical control pressed (so button-up releases the
        // right key even if the layer changed mid-hold).
        public readonly ushort[] HeldVkByControl = new ushort[16];

        public int LastAbsX = int.MinValue;
        public int LastAbsY = int.MinValue;

        public LayerRuntime Active => Layers[Math.Clamp(ActiveLayer, 0, Layers.Length - 1)];
    }

    private readonly RawInputListener _listener = new();
    private readonly EventCorrelator _correlator = new();
    private readonly MouseHook _hook;
    private readonly KeyInjector _injector = new();
    private InterceptionBackend? _interception;
    private VigemOutput? _vigem; // created on first use, kept for app lifetime

    // Swapped atomically (copy-on-write); read on hot paths without locks.
    private volatile Dictionary<IntPtr, DeviceRuntime> _byHandle = new();
    private volatile Dictionary<string, DeviceRuntime> _byMatchKey = new();
    private readonly object _rebuildLock = new();
    private List<DeviceInfo> _devices = new();

    private readonly AppSettings _settings;
    private volatile bool _masterEnabled;

    /// <summary>True while the hook swallows all hardware cursor movement.</summary>
    private volatile bool _moveCaptureActive;

    private Thread? _tickThread;
    private volatile bool _running;

    /// <summary>Raised on an engine thread; marshal to UI dispatcher yourself.</summary>
    public event Action<ActivitySample>? Activity;
    /// <summary>Raised when the attached device set changes (hot-plug).</summary>
    public event Action? DevicesChanged;
    /// <summary>Raised on an engine thread when a device's active layer changes (path, layerIndex, layerName).</summary>
    public event Action<string, int, string>? LayerChanged;

    public RemapEngine(AppSettings settings)
    {
        _settings = settings;
        _masterEnabled = settings.MasterEnabled;
        _hook = new MouseHook(_correlator, ShouldBlock);
        _listener.RawEvent += OnRawEvent;
        _listener.DevicesChanged += OnDevicesChanged;
    }

    public IReadOnlyList<DeviceInfo> Devices => _devices;

    public bool MasterEnabled
    {
        get => _masterEnabled;
        set
        {
            _masterEnabled = value;
            _settings.MasterEnabled = value;
            RebuildRuntimes();
            if (!value)
                _injector.ReleaseAll();
        }
    }

    /// <summary>Current active layer for a device (UI polling).</summary>
    public bool TryGetActiveLayer(string devicePath, out int index, out string name)
    {
        var map = _byHandle;
        foreach (var rt in map.Values)
        {
            if (rt.Info.Path == devicePath && rt.Layers.Length > 0)
            {
                index = Math.Clamp(rt.ActiveLayer, 0, rt.Layers.Length - 1);
                name = rt.Layers[index].Config.Name;
                return true;
            }
        }
        index = 0;
        name = "";
        return false;
    }

    /// <summary>True when the Interception kernel driver is doing the blocking.</summary>
    public bool DriverActive => _interception != null;

    /// <summary>Gamepad output state for the UI: null = not in use.</summary>
    public string? GamepadStatus => _vigem?.Status;
    public bool GamepadAvailable => _vigem?.Available ?? false;

    public void Start()
    {
        _running = true;
        RefreshDevices();
        _listener.Start();

        // Prefer the kernel driver backend when installed: it blocks input
        // before games (raw input readers) can see it, and injects keys at
        // driver level. Fall back to the user-mode hook otherwise.
        try
        {
            _interception = new InterceptionBackend(ProcessInterceptedMouse);
            _interception.Start();
            _injector.ExternalKeySender = _interception.SendKey;
        }
        catch
        {
            _interception = null;
            _hook.Start();
        }

        _tickThread = new Thread(TickLoop)
        {
            Name = "EngineClock",
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
        };
        _tickThread.Start();
    }

    private void TickLoop()
    {
        // ~125 Hz engine clock.
        while (_running)
        {
            var map = _byHandle;
            foreach (var rt in map.Values)
                rt.Movement.Tick();
            Thread.Sleep(8);
        }
    }

    /// <summary>Re-enumerate devices and rebuild runtime tables (hot-plug or startup).</summary>
    public void RefreshDevices()
    {
        lock (_rebuildLock)
        {
            _devices = DeviceEnumerator.EnumerateMice();
            RebuildRuntimesLocked();
        }
        DevicesChanged?.Invoke();
    }

    /// <summary>Call after any profile/settings edit.</summary>
    public void RebuildRuntimes()
    {
        lock (_rebuildLock)
            RebuildRuntimesLocked();
    }

    private void RebuildRuntimesLocked()
    {
        var old = _byHandle;
        var fresh = new Dictionary<IntPtr, DeviceRuntime>();

        // Spin up the virtual gamepad the first time any enabled profile's
        // layer asks for stick output (kept alive afterward — plugging and
        // unplugging a virtual pad repeatedly confuses games).
        if (_vigem == null)
        {
            foreach (var dev in _devices)
            {
                var p = _settings.GetOrCreateProfile(dev.Path, dev.FriendlyName);
                if (p.Enabled && p.Layers.Exists(l => l.Movement.Output != MovementOutput.Keys))
                {
                    _vigem = new VigemOutput();
                    break;
                }
            }
        }

        foreach (var dev in _devices)
        {
            var profile = _settings.GetOrCreateProfile(dev.Path, dev.FriendlyName);

            DeviceRuntime rt;
            if (old.TryGetValue(dev.Handle, out var prev) && prev.Info.Path == dev.Path)
            {
                rt = prev;
                rt.Info = dev;
                rt.Profile = profile;
            }
            else
            {
                rt = new DeviceRuntime
                {
                    Info = dev,
                    Profile = profile,
                    Movement = new MovementEngine(_injector),
                };
            }

            rt.RemapActive = _masterEnabled && profile.Enabled;

            // Build layer runtimes.
            var layers = new LayerRuntime[profile.Layers.Count];
            for (int i = 0; i < layers.Length; i++)
            {
                var lr = new LayerRuntime { Config = profile.Layers[i] };
                foreach (var (control, binding) in profile.Layers[i].Bindings)
                {
                    int c = (int)control;
                    lr.Actions[c] = binding.Action;
                    lr.Vks[c] = binding.Action == BindingAction.Key ? KeyCatalog.ToVk(binding.Key) : (ushort)0;
                    lr.Targets[c] = binding.TargetLayer;
                }
                layers[i] = lr;
            }
            rt.Layers = layers;

            // Keep the active layer if still valid; drop any in-flight shift.
            if (rt.ActiveLayer >= layers.Length) rt.ActiveLayer = 0;
            rt.ShiftControl = null;

            rt.Movement.Configure(rt.Active.Config.Movement, profile.Enabled, _masterEnabled, _vigem);

            fresh[dev.Handle] = rt;
        }

        // Devices that vanished: release anything they were holding.
        foreach (var (handle, rt) in old)
            if (!fresh.ContainsKey(handle))
                rt.Movement.ResetOutputs();

        // Hardware-id lookup for the driver backend (VID/PID-based; when two
        // identical devices share an id, the remap-enabled one wins).
        var byKey = new Dictionary<string, DeviceRuntime>(StringComparer.OrdinalIgnoreCase);
        foreach (var rt in fresh.Values)
        {
            string? key = MatchKeyFrom(rt.Info.Path);
            if (key == null) continue;
            if (!byKey.TryGetValue(key, out var existing) || (!existing.Profile.Enabled && rt.Profile.Enabled))
                byKey[key] = rt;
        }

        _byHandle = fresh;
        _byMatchKey = byKey;
        RecomputeMoveCapture(fresh);
    }

    /// <summary>
    /// Canonical "VID_xxxx&amp;PID_xxxx[&amp;MI_xx]" key extracted from either a raw-input
    /// device path or an Interception hardware id, used to correlate the two worlds.
    /// </summary>
    internal static string? MatchKeyFrom(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        string s = id.ToUpperInvariant();

        static string? Grab(string src, string token, int len)
        {
            int i = src.IndexOf(token, StringComparison.Ordinal);
            return i >= 0 && i + len <= src.Length ? src.Substring(i, len) : null;
        }

        string? vid = Grab(s, "VID_", 8);
        string? pid = Grab(s, "PID_", 8);
        if (vid == null || pid == null) return null;
        string? mi = Grab(s, "MI_", 5);
        return mi == null ? $"{vid}&{pid}" : $"{vid}&{pid}&{mi}";
    }

    private void RecomputeMoveCapture(Dictionary<IntPtr, DeviceRuntime> map)
    {
        bool capture = false;
        if (_masterEnabled)
        {
            foreach (var rt in map.Values)
            {
                var m = rt.Layers.Length > 0 ? rt.Active.Config.Movement : null;
                if (rt.RemapActive && m is { Enabled: true, BlockPointer: true })
                {
                    capture = true;
                    break;
                }
            }
        }
        _moveCaptureActive = capture;
    }

    // ------------------------------------------------------------------
    // Layer switching
    // ------------------------------------------------------------------
    private void SwitchLayer(DeviceRuntime rt, int target)
    {
        if (rt.Layers.Length == 0) return;
        target = Math.Clamp(target, 0, rt.Layers.Length - 1);
        if (target == rt.ActiveLayer) return;

        rt.ActiveLayer = target;

        // "Movement should reset": Configure() releases held movement keys /
        // recenters the stick and clears state, then applies the new layer.
        rt.Movement.Configure(rt.Active.Config.Movement, rt.Profile.Enabled, _masterEnabled, _vigem);

        RecomputeMoveCapture(_byHandle);
        LayerChanged?.Invoke(rt.Info.Path, target, rt.Active.Config.Name);
    }

    // ------------------------------------------------------------------
    // Hot path 1: raw input thread
    // ------------------------------------------------------------------
    private void OnRawEvent(RawMouseEvent e)
    {
        // Driver backend active: remapping already happened at kernel level
        // before this event was ever generated. Raw input only feeds the UI
        // activity lights for forwarded (non-remapped) events here.
        if (_interception != null)
        {
            if (e.Device != IntPtr.Zero &&
                _byHandle.TryGetValue(e.Device, out var known))
            {
                Activity?.Invoke(new ActivitySample(known.Info.Path, e.Dx, e.Dy, e.ButtonFlags != 0));
            }
            return;
        }

        // Software-injected events (including our own re-injected moves):
        // keep button FIFOs aligned, never remap, never re-inject.
        if (e.Device == IntPtr.Zero)
        {
            PushButtonKinds(e, IntPtr.Zero);
            return;
        }

        var map = _byHandle;
        map.TryGetValue(e.Device, out var rt);

        // ---- movement ----
        int dx = e.Dx, dy = e.Dy;
        bool absoluteMove = false;
        if (e.IsAbsolute)
        {
            absoluteMove = true;
            if (rt != null)
            {
                if (rt.LastAbsX != int.MinValue) { dx = e.Dx - rt.LastAbsX; dy = e.Dy - rt.LastAbsY; }
                else { dx = 0; dy = 0; }
                rt.LastAbsX = e.Dx;
                rt.LastAbsY = e.Dy;
            }
        }

        bool hasMotion = dx != 0 || dy != 0 || absoluteMove;
        if (hasMotion)
        {
            var movement = rt != null && rt.RemapActive ? rt.Active.Config.Movement : null;

            if (movement is { Enabled: true } && (dx != 0 || dy != 0))
                rt!.Movement.AddDelta(dx, dy);

            bool deviceBlocked = movement is { Enabled: true, BlockPointer: true };
            if (_moveCaptureActive && !deviceBlocked)
            {
                // The hook is swallowing all hardware moves; put this allowed
                // device's movement back.
                if (absoluteMove)
                    _injector.InjectMouseMove(e.Dx, e.Dy, absolute: true, virtualDesk: e.IsVirtualDesktop);
                else
                    _injector.InjectMouseMove(dx, dy, absolute: false, virtualDesk: false);
            }
        }

        // ---- buttons / wheel: feed correlator, then remap ----
        PushButtonKinds(e, e.Device);

        if (rt != null && rt.RemapActive && e.ButtonFlags != 0)
            HandleButtons(rt, e.ButtonFlags, e.WheelDelta);

        if (rt != null)
            Activity?.Invoke(new ActivitySample(rt.Info.Path, dx, dy, e.ButtonFlags != 0));
    }

    private void PushButtonKinds(RawMouseEvent e, IntPtr device)
    {
        ushort f = e.ButtonFlags;
        if (f == 0) return;
        if ((f & RI_MOUSE_LEFT_BUTTON_DOWN) != 0) _correlator.Push(HookEventKind.LeftDown, device);
        if ((f & RI_MOUSE_LEFT_BUTTON_UP) != 0) _correlator.Push(HookEventKind.LeftUp, device);
        if ((f & RI_MOUSE_RIGHT_BUTTON_DOWN) != 0) _correlator.Push(HookEventKind.RightDown, device);
        if ((f & RI_MOUSE_RIGHT_BUTTON_UP) != 0) _correlator.Push(HookEventKind.RightUp, device);
        if ((f & RI_MOUSE_MIDDLE_BUTTON_DOWN) != 0) _correlator.Push(HookEventKind.MiddleDown, device);
        if ((f & RI_MOUSE_MIDDLE_BUTTON_UP) != 0) _correlator.Push(HookEventKind.MiddleUp, device);
        if ((f & RI_MOUSE_BUTTON_4_DOWN) != 0) _correlator.Push(HookEventKind.X1Down, device);
        if ((f & RI_MOUSE_BUTTON_4_UP) != 0) _correlator.Push(HookEventKind.X1Up, device);
        if ((f & RI_MOUSE_BUTTON_5_DOWN) != 0) _correlator.Push(HookEventKind.X2Down, device);
        if ((f & RI_MOUSE_BUTTON_5_UP) != 0) _correlator.Push(HookEventKind.X2Up, device);
        if ((f & RI_MOUSE_WHEEL) != 0) _correlator.Push(HookEventKind.Wheel, device);
        if ((f & RI_MOUSE_HWHEEL) != 0) _correlator.Push(HookEventKind.HWheel, device);
    }

    private void HandleButtons(DeviceRuntime rt, ushort f, short wheelDelta)
    {
        if ((f & RI_MOUSE_LEFT_BUTTON_DOWN) != 0) ControlDown(rt, MouseControl.LeftButton);
        if ((f & RI_MOUSE_LEFT_BUTTON_UP) != 0) ControlUp(rt, MouseControl.LeftButton);
        if ((f & RI_MOUSE_RIGHT_BUTTON_DOWN) != 0) ControlDown(rt, MouseControl.RightButton);
        if ((f & RI_MOUSE_RIGHT_BUTTON_UP) != 0) ControlUp(rt, MouseControl.RightButton);
        if ((f & RI_MOUSE_MIDDLE_BUTTON_DOWN) != 0) ControlDown(rt, MouseControl.MiddleButton);
        if ((f & RI_MOUSE_MIDDLE_BUTTON_UP) != 0) ControlUp(rt, MouseControl.MiddleButton);
        if ((f & RI_MOUSE_BUTTON_4_DOWN) != 0) ControlDown(rt, MouseControl.XButton1);
        if ((f & RI_MOUSE_BUTTON_4_UP) != 0) ControlUp(rt, MouseControl.XButton1);
        if ((f & RI_MOUSE_BUTTON_5_DOWN) != 0) ControlDown(rt, MouseControl.XButton2);
        if ((f & RI_MOUSE_BUTTON_5_UP) != 0) ControlUp(rt, MouseControl.XButton2);

        if ((f & RI_MOUSE_WHEEL) != 0 && wheelDelta != 0)
        {
            var control = wheelDelta > 0 ? MouseControl.WheelUp : MouseControl.WheelDown;
            int detents = Math.Max(1, Math.Abs(wheelDelta) / 120);
            for (int i = 0; i < detents; i++) WheelAction(rt, control);
        }
        if ((f & RI_MOUSE_HWHEEL) != 0 && wheelDelta != 0)
        {
            var control = wheelDelta > 0 ? MouseControl.WheelTiltRight : MouseControl.WheelTiltLeft;
            WheelAction(rt, control);
        }
    }

    private void ControlDown(DeviceRuntime rt, MouseControl control)
    {
        int c = (int)control;
        var layer = rt.Active;
        switch (layer.Actions[c])
        {
            case BindingAction.Key:
                ushort vk = layer.Vks[c];
                if (vk != 0)
                {
                    rt.HeldVkByControl[c] = vk;
                    _injector.Press(vk);
                }
                break;

            case BindingAction.LayerShift:
                if (rt.ShiftControl == null)
                {
                    rt.ShiftControl = control;
                    rt.LayerBeforeShift = rt.ActiveLayer;
                    SwitchLayer(rt, layer.Targets[c]);
                }
                break;

            case BindingAction.LayerToggle:
                SwitchLayer(rt, rt.ActiveLayer == layer.Targets[c] ? 0 : layer.Targets[c]);
                break;

            case BindingAction.LayerCycle:
                SwitchLayer(rt, (rt.ActiveLayer + 1) % Math.Max(1, rt.Layers.Length));
                break;
        }
    }

    private void ControlUp(DeviceRuntime rt, MouseControl control)
    {
        int c = (int)control;

        // Releasing the shift button returns to the pre-shift layer, no matter
        // what the current layer binds this control to.
        if (rt.ShiftControl == control)
        {
            rt.ShiftControl = null;
            SwitchLayer(rt, rt.LayerBeforeShift);
            return;
        }

        ushort vk = rt.HeldVkByControl[c];
        if (vk != 0)
        {
            rt.HeldVkByControl[c] = 0;
            _injector.Release(vk);
        }
    }

    private void WheelAction(DeviceRuntime rt, MouseControl control)
    {
        int c = (int)control;
        var layer = rt.Active;
        switch (layer.Actions[c])
        {
            case BindingAction.Key:
                if (layer.Vks[c] != 0) _injector.Tap(layer.Vks[c]);
                break;
            case BindingAction.LayerToggle:
            case BindingAction.LayerShift: // no "up" event on a wheel — treat as toggle
                SwitchLayer(rt, rt.ActiveLayer == layer.Targets[c] ? 0 : layer.Targets[c]);
                break;
            case BindingAction.LayerCycle:
                SwitchLayer(rt, (rt.ActiveLayer + 1) % Math.Max(1, rt.Layers.Length));
                break;
        }
    }

    // ------------------------------------------------------------------
    // Hot path 2 (driver mode): every hardware mouse stroke, pre-Windows
    // ------------------------------------------------------------------
    private bool ProcessInterceptedMouse(string hardwareId, ref Interop.InterceptionNative.MouseStroke stroke)
    {
        if (!_masterEnabled) return true;

        string? key = MatchKeyFrom(hardwareId);
        if (key == null || !_byMatchKey.TryGetValue(key, out var rt) ||
            !rt.RemapActive || rt.Layers.Length == 0)
            return true;

        var layer = rt.Active;
        var m = layer.Config.Movement;

        // ---- movement ----
        bool isAbs = (stroke.flags & Interop.InterceptionNative.MOUSE_MOVE_ABSOLUTE) != 0;
        int dx = stroke.x, dy = stroke.y;
        if (isAbs)
        {
            if (rt.LastAbsX != int.MinValue) { dx = stroke.x - rt.LastAbsX; dy = stroke.y - rt.LastAbsY; }
            else { dx = 0; dy = 0; }
            rt.LastAbsX = stroke.x;
            rt.LastAbsY = stroke.y;
        }

        if (m.Enabled && (dx != 0 || dy != 0))
            rt.Movement.AddDelta(dx, dy);

        bool blockMove = m.Enabled && m.BlockPointer;
        if (blockMove)
        {
            stroke.x = 0;
            stroke.y = 0;
            stroke.flags &= unchecked((ushort)~(Interop.InterceptionNative.MOUSE_MOVE_ABSOLUTE |
                                                Interop.InterceptionNative.MOUSE_VIRTUAL_DESKTOP));
        }

        // ---- buttons: consume bound controls, keep the rest ----
        ushort state = stroke.state;

        void HandleDown(ushort bit, MouseControl control)
        {
            if ((state & bit) == 0) return;
            if (layer.Actions[(int)control] != BindingAction.None ||
                (rt.ShiftControl != null && rt.ShiftControl == control))
            {
                ControlDown(rt, control);
                state &= unchecked((ushort)~bit);
            }
        }
        void HandleUp(ushort bit, MouseControl control)
        {
            if ((state & bit) == 0) return;
            // A held shift's button-up must be consumed even if the now-active
            // layer leaves this control unbound.
            if (layer.Actions[(int)control] != BindingAction.None ||
                rt.ShiftControl == control || rt.HeldVkByControl[(int)control] != 0)
            {
                ControlUp(rt, control);
                state &= unchecked((ushort)~bit);
            }
        }

        HandleDown(Interop.InterceptionNative.MOUSE_LEFT_BUTTON_DOWN, MouseControl.LeftButton);
        HandleUp(Interop.InterceptionNative.MOUSE_LEFT_BUTTON_UP, MouseControl.LeftButton);
        HandleDown(Interop.InterceptionNative.MOUSE_RIGHT_BUTTON_DOWN, MouseControl.RightButton);
        HandleUp(Interop.InterceptionNative.MOUSE_RIGHT_BUTTON_UP, MouseControl.RightButton);
        HandleDown(Interop.InterceptionNative.MOUSE_MIDDLE_BUTTON_DOWN, MouseControl.MiddleButton);
        HandleUp(Interop.InterceptionNative.MOUSE_MIDDLE_BUTTON_UP, MouseControl.MiddleButton);
        HandleDown(Interop.InterceptionNative.MOUSE_BUTTON_4_DOWN, MouseControl.XButton1);
        HandleUp(Interop.InterceptionNative.MOUSE_BUTTON_4_UP, MouseControl.XButton1);
        HandleDown(Interop.InterceptionNative.MOUSE_BUTTON_5_DOWN, MouseControl.XButton2);
        HandleUp(Interop.InterceptionNative.MOUSE_BUTTON_5_UP, MouseControl.XButton2);

        // ---- wheel ----
        if ((state & Interop.InterceptionNative.MOUSE_WHEEL) != 0 && stroke.rolling != 0)
        {
            var control = stroke.rolling > 0 ? MouseControl.WheelUp : MouseControl.WheelDown;
            if (layer.Actions[(int)control] != BindingAction.None)
            {
                int detents = Math.Max(1, Math.Abs((int)stroke.rolling) / 120);
                for (int i = 0; i < detents; i++) WheelAction(rt, control);
                state &= unchecked((ushort)~Interop.InterceptionNative.MOUSE_WHEEL);
            }
        }
        if ((state & Interop.InterceptionNative.MOUSE_HWHEEL) != 0 && stroke.rolling != 0)
        {
            var control = stroke.rolling > 0 ? MouseControl.WheelTiltRight : MouseControl.WheelTiltLeft;
            if (layer.Actions[(int)control] != BindingAction.None)
            {
                WheelAction(rt, control);
                state &= unchecked((ushort)~Interop.InterceptionNative.MOUSE_HWHEEL);
            }
        }

        if ((state & (Interop.InterceptionNative.MOUSE_WHEEL | Interop.InterceptionNative.MOUSE_HWHEEL)) == 0 &&
            (stroke.state & (Interop.InterceptionNative.MOUSE_WHEEL | Interop.InterceptionNative.MOUSE_HWHEEL)) != 0)
        {
            stroke.rolling = 0; // wheel consumed
        }

        stroke.state = state;

        Activity?.Invoke(new ActivitySample(rt.Info.Path, dx, dy, stroke.state != 0));

        // Forward only if something survived the remap.
        bool motionLeft = !blockMove && (stroke.x != 0 || stroke.y != 0 || isAbs);
        return state != 0 || motionLeft;
    }

    // ------------------------------------------------------------------
    // Hot path 2 (hook mode): decide whether to swallow an event
    // ------------------------------------------------------------------
    private bool ShouldBlock(IntPtr device, HookEventKind kind)
    {
        if (!_masterEnabled) return false;

        // Movement: global exclusive-capture decision (device is not known
        // here by design — allowed devices are re-injected instead).
        if (kind == HookEventKind.Move)
            return _moveCaptureActive;

        var map = _byHandle;
        if (!map.TryGetValue(device, out var rt) || !rt.RemapActive || rt.Layers.Length == 0)
            return false;

        var layer = rt.Active;
        bool Bound(MouseControl c) => layer.Actions[(int)c] != BindingAction.None;

        // While a shift is held, its control must stay blocked so the game
        // never sees the raw button-up.
        if (rt.ShiftControl != null)
        {
            var sc = rt.ShiftControl.Value;
            switch (kind)
            {
                case HookEventKind.LeftDown or HookEventKind.LeftUp when sc == MouseControl.LeftButton:
                case HookEventKind.RightDown or HookEventKind.RightUp when sc == MouseControl.RightButton:
                case HookEventKind.MiddleDown or HookEventKind.MiddleUp when sc == MouseControl.MiddleButton:
                case HookEventKind.X1Down or HookEventKind.X1Up when sc == MouseControl.XButton1:
                case HookEventKind.X2Down or HookEventKind.X2Up when sc == MouseControl.XButton2:
                    return true;
            }
        }

        return kind switch
        {
            HookEventKind.LeftDown or HookEventKind.LeftUp => Bound(MouseControl.LeftButton),
            HookEventKind.RightDown or HookEventKind.RightUp => Bound(MouseControl.RightButton),
            HookEventKind.MiddleDown or HookEventKind.MiddleUp => Bound(MouseControl.MiddleButton),
            HookEventKind.X1Down or HookEventKind.X1Up => Bound(MouseControl.XButton1),
            HookEventKind.X2Down or HookEventKind.X2Up => Bound(MouseControl.XButton2),
            HookEventKind.Wheel => Bound(MouseControl.WheelUp) || Bound(MouseControl.WheelDown),
            HookEventKind.HWheel => Bound(MouseControl.WheelTiltLeft) || Bound(MouseControl.WheelTiltRight),
            _ => false,
        };
    }

    private void OnDevicesChanged() => RefreshDevices();

    public void Dispose()
    {
        _running = false;
        _tickThread?.Join(1000);
        _injector.ReleaseAll();          // release held keys while the driver path is still up
        _injector.ExternalKeySender = null;
        _interception?.Dispose();
        _hook.Dispose();
        _listener.Dispose();
        _injector.Dispose();
        _vigem?.Dispose();
    }
}

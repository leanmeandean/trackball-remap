using System;
using System.Threading;
using TrackballRemap.Config;

namespace TrackballRemap.Core;

/// <summary>
/// Converts trackball deltas into WASD-style key presses.
/// Deltas arrive on the raw-input thread; Tick() runs on the shared 8 ms
/// engine clock. Two modes:
///   Hold  - key held while the ball is rolling (velocity above deadzone)
///   Pulse - one key tap per fixed amount of travel
/// </summary>
public sealed class MovementEngine
{
    private readonly KeyInjector _injector;

    // Written on raw-input thread, consumed on tick thread.
    private int _pendingDx;
    private int _pendingDy;

    // Velocity smoothing ring buffer (Hold mode).
    private readonly double[] _histX = new double[16];
    private readonly double[] _histY = new double[16];
    private int _histPos;

    // Held key state per axis: -1, 0, +1
    private int _heldX;
    private int _heldY;
    private long _lastActiveXMs;
    private long _lastActiveYMs;

    // Pulse accumulators.
    private double _accX;
    private double _accY;

    // Joystick-mode virtual stick position (clamped displacement).
    private double _posX;
    private double _posY;

    // Snapshot of config, swapped atomically from the UI thread.
    private volatile MovementConfig _config = new();
    private ushort _vkUp, _vkDown, _vkLeft, _vkRight;
    private volatile bool _active;

    // Gamepad output (null when unavailable or output is Keys).
    private volatile VigemOutput? _vigem;
    private StickSlot _stickSlot;
    private bool _stickOutput;

    public MovementEngine(KeyInjector injector)
    {
        _injector = injector;
    }

    /// <summary>Apply a new configuration (called from UI thread).</summary>
    public void Configure(MovementConfig config, bool deviceEnabled, bool masterEnabled,
        VigemOutput? vigem = null)
    {
        // Release any held keys / recenter stick using the OLD bindings before swapping.
        ResetOutputs();

        _config = config;
        _vkUp = KeyCatalog.ToVk(config.KeyUp);
        _vkDown = KeyCatalog.ToVk(config.KeyDown);
        _vkLeft = KeyCatalog.ToVk(config.KeyLeft);
        _vkRight = KeyCatalog.ToVk(config.KeyRight);

        _stickOutput = config.Output != MovementOutput.Keys;
        _stickSlot = config.Output == MovementOutput.RightStick ? StickSlot.Right : StickSlot.Left;
        _vigem = _stickOutput ? vigem : null;

        _active = masterEnabled && deviceEnabled && config.Enabled;
    }

    /// <summary>Called from the raw-input thread for every relative motion packet.</summary>
    public void AddDelta(int dx, int dy)
    {
        if (!_active) return;
        Interlocked.Add(ref _pendingDx, dx);
        Interlocked.Add(ref _pendingDy, dy);
    }

    /// <summary>Called on the shared engine clock (~every 8 ms).</summary>
    public void Tick()
    {
        if (!_active) return;
        var cfg = _config;

        double dx = Interlocked.Exchange(ref _pendingDx, 0);
        double dy = Interlocked.Exchange(ref _pendingDy, 0);
        if (cfg.InvertX) dx = -dx;
        if (cfg.InvertY) dy = -dy;

        if (_stickOutput)
        {
            TickStick(cfg, dx, dy);
            return;
        }

        switch (cfg.Mode)
        {
            case MovementMode.Hold: TickHold(cfg, dx, dy); break;
            case MovementMode.Pulse: TickPulse(cfg, dx, dy); break;
            case MovementMode.Joystick: TickJoystick(cfg, dx, dy); break;
        }
    }

    /// <summary>
    /// Analog gamepad-stick output. Two feels, selected by Mode:
    ///   Joystick mode  — POSITION: clamped ball displacement IS the stick
    ///                    position (roll out and it stays deflected; roll back
    ///                    to recenter). EngageDistance = full-tilt distance.
    ///   Hold/Pulse     — VELOCITY: roll speed is the deflection; the stick
    ///                    recenters when the ball rests. Deadzone applies;
    ///                    StickSensitivity = counts/tick for full tilt.
    /// Screen +Y is down but stick +Y is up, so Y is negated (InvertY on top).
    /// </summary>
    private void TickStick(MovementConfig cfg, double dx, double dy)
    {
        var vigem = _vigem;
        if (vigem == null) return;

        double nx, ny;
        if (cfg.Mode == MovementMode.Joystick)
        {
            double throwDist = Math.Max(10, cfg.EngageDistance);
            _posX = Math.Clamp(_posX + dx, -throwDist, throwDist);
            _posY = Math.Clamp(_posY + dy, -throwDist, throwDist);
            nx = _posX / throwDist;
            ny = _posY / throwDist;
        }
        else
        {
            int window = Math.Clamp(cfg.Smoothing, 1, _histX.Length);
            _histX[_histPos] = dx;
            _histY[_histPos] = dy;
            _histPos = (_histPos + 1) % _histX.Length;

            double vx = 0, vy = 0;
            for (int i = 0; i < window; i++)
            {
                int idx = (_histPos - 1 - i + _histX.Length) % _histX.Length;
                vx += _histX[idx];
                vy += _histY[idx];
            }
            vx /= window;
            vy /= window;

            double sens = Math.Max(0.5, cfg.StickSensitivity);
            nx = Scale(vx, cfg.Deadzone, sens);
            ny = Scale(vy, cfg.Deadzone, sens);

            static double Scale(double v, double dz, double sens)
            {
                double mag = Math.Abs(v);
                if (mag <= dz) return 0;
                return Math.Sign(v) * Math.Min(1.0, (mag - dz) / sens);
            }
        }

        vigem.SetStick(_stickSlot, nx, -ny); // negate: screen-down -> stick-down
    }

    private void TickHold(MovementConfig cfg, double dx, double dy)
    {
        int window = Math.Clamp(cfg.Smoothing, 1, _histX.Length);
        _histX[_histPos] = dx;
        _histY[_histPos] = dy;
        _histPos = (_histPos + 1) % _histX.Length;

        double vx = 0, vy = 0;
        for (int i = 0; i < window; i++)
        {
            int idx = (_histPos - 1 - i + _histX.Length) % _histX.Length;
            vx += _histX[idx];
            vy += _histY[idx];
        }
        vx /= window;
        vy /= window;

        long now = Environment.TickCount64;
        _heldX = UpdateAxis(vx, cfg.Deadzone, _heldX, _vkLeft, _vkRight, ref _lastActiveXMs, now, cfg.ReleaseDelayMs);
        _heldY = UpdateAxis(vy, cfg.Deadzone, _heldY, _vkUp, _vkDown, ref _lastActiveYMs, now, cfg.ReleaseDelayMs);
    }

    /// <summary>
    /// Axis state machine. neg = key for negative delta (left/up), pos = positive (right/down).
    /// Note: screen coordinates put +Y downward, so vy&gt;0 means "ball rolled toward you" = Down/S.
    /// </summary>
    private int UpdateAxis(double v, double deadzone, int held, ushort negKey, ushort posKey,
        ref long lastActiveMs, long now, int releaseDelayMs)
    {
        int dir = 0;
        if (v > deadzone) dir = 1;
        else if (v < -deadzone) dir = -1;

        if (dir != 0)
        {
            lastActiveMs = now;
            if (held != dir)
            {
                if (held == 1) _injector.Release(posKey);
                else if (held == -1) _injector.Release(negKey);
                if (dir == 1) _injector.Press(posKey);
                else _injector.Press(negKey);
            }
            return dir;
        }

        // Below deadzone: hold until release delay expires.
        if (held != 0 && now - lastActiveMs >= releaseDelayMs)
        {
            if (held == 1) _injector.Release(posKey);
            else _injector.Release(negKey);
            return 0;
        }
        return held;
    }

    /// <summary>
    /// Joystick mode: the ball's clamped displacement acts like a stick position.
    /// Roll past the engage distance and the key HOLDS (even with the ball at rest);
    /// roll back toward center to release. Hysteresis prevents flutter at the edge.
    /// </summary>
    private void TickJoystick(MovementConfig cfg, double dx, double dy)
    {
        double engage = Math.Max(10, cfg.EngageDistance);
        double limit = engage * 1.5;     // stick "throw" — keeps re-centering quick
        double releaseAt = engage * 0.7; // hysteresis

        _posX = Math.Clamp(_posX + dx, -limit, limit);
        _posY = Math.Clamp(_posY + dy, -limit, limit);

        _heldX = UpdateAxisPosition(_posX, engage, releaseAt, _heldX, _vkLeft, _vkRight);
        _heldY = UpdateAxisPosition(_posY, engage, releaseAt, _heldY, _vkUp, _vkDown);
    }

    private int UpdateAxisPosition(double pos, double engage, double releaseAt,
        int held, ushort negKey, ushort posKey)
    {
        int dir = held;
        if (pos >= engage) dir = 1;
        else if (pos <= -engage) dir = -1;
        else if (Math.Abs(pos) <= releaseAt) dir = 0;
        // between releaseAt and engage: keep current state (hysteresis band)

        if (dir == held) return held;

        if (held == 1) _injector.Release(posKey);
        else if (held == -1) _injector.Release(negKey);
        if (dir == 1) _injector.Press(posKey);
        else if (dir == -1) _injector.Press(negKey);
        return dir;
    }

    private void TickPulse(MovementConfig cfg, double dx, double dy)
    {
        double dist = Math.Max(5, cfg.PulseDistance);
        _accX += dx;
        _accY += dy;

        while (Math.Abs(_accX) >= dist)
        {
            _injector.Tap(_accX > 0 ? _vkRight : _vkLeft);
            _accX -= Math.Sign(_accX) * dist;
        }
        while (Math.Abs(_accY) >= dist)
        {
            _injector.Tap(_accY > 0 ? _vkDown : _vkUp);
            _accY -= Math.Sign(_accY) * dist;
        }
    }

    /// <summary>Release held keys, recenter the stick, clear state.</summary>
    public void ResetOutputs()
    {
        _vigem?.SetStick(_stickSlot, 0, 0);
        if (_heldX == 1) _injector.Release(_vkRight);
        else if (_heldX == -1) _injector.Release(_vkLeft);
        if (_heldY == 1) _injector.Release(_vkDown);
        else if (_heldY == -1) _injector.Release(_vkUp);
        _heldX = _heldY = 0;
        _accX = _accY = 0;
        _posX = _posY = 0;
        Array.Clear(_histX);
        Array.Clear(_histY);
        _pendingDx = 0;
        _pendingDy = 0;
    }
}

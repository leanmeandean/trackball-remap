using System;
using static TrackballRemap.Interop.VigemNative;

namespace TrackballRemap.Core;

public enum StickSlot { Left, Right }

/// <summary>
/// One shared virtual Xbox 360 controller (via the ViGEmBus kernel driver).
/// Movement engines write normalized stick deflections; the report is
/// submitted whenever a value changes. Thread-safe.
/// </summary>
public sealed class VigemOutput : IDisposable
{
    private readonly object _lock = new();
    private IntPtr _client;
    private IntPtr _target;
    private XUSB_REPORT _report;
    private bool _ok;
    private string _status = "not initialized";

    public bool Available => _ok;
    public string Status => _status;

    public VigemOutput()
    {
        try
        {
            _client = vigem_alloc();
            if (_client == IntPtr.Zero) { _status = "client allocation failed"; return; }

            uint err = vigem_connect(_client);
            if (err != VIGEM_ERROR_NONE)
            {
                _status = "ViGEmBus driver not installed";
                vigem_free(_client);
                _client = IntPtr.Zero;
                return;
            }

            _target = vigem_target_x360_alloc();
            err = vigem_target_add(_client, _target);
            if (err != VIGEM_ERROR_NONE)
            {
                _status = $"virtual pad plug-in failed (0x{err:X8})";
                vigem_target_free(_target);
                _target = IntPtr.Zero;
                vigem_disconnect(_client);
                vigem_free(_client);
                _client = IntPtr.Zero;
                return;
            }

            _ok = true;
            _status = "virtual Xbox 360 pad active";
        }
        catch (DllNotFoundException)
        {
            _status = "ViGEmClient.dll missing";
        }
        catch (Exception ex)
        {
            _status = "gamepad init error: " + ex.Message;
        }
    }

    /// <summary>Set a stick to normalized deflection (-1..1 per axis). +Y = up.</summary>
    public void SetStick(StickSlot slot, double nx, double ny)
    {
        if (!_ok) return;
        short x = ToShort(nx);
        short y = ToShort(ny);

        lock (_lock)
        {
            bool changed;
            if (slot == StickSlot.Left)
            {
                changed = _report.sThumbLX != x || _report.sThumbLY != y;
                _report.sThumbLX = x;
                _report.sThumbLY = y;
            }
            else
            {
                changed = _report.sThumbRX != x || _report.sThumbRY != y;
                _report.sThumbRX = x;
                _report.sThumbRY = y;
            }
            if (changed)
                vigem_target_x360_update(_client, _target, _report);
        }
    }

    private static short ToShort(double n)
    {
        n = Math.Clamp(n, -1.0, 1.0);
        return (short)Math.Round(n * 32767.0);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (!_ok && _client == IntPtr.Zero) return;
            _ok = false;
            try
            {
                if (_target != IntPtr.Zero)
                {
                    vigem_target_remove(_client, _target);
                    vigem_target_free(_target);
                    _target = IntPtr.Zero;
                }
                if (_client != IntPtr.Zero)
                {
                    vigem_disconnect(_client);
                    vigem_free(_client);
                    _client = IntPtr.Zero;
                }
            }
            catch
            {
                // process teardown
            }
        }
    }
}

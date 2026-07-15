using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace TrackballRemap.Config;

public enum MovementMode
{
    /// <summary>Rolling the ball holds the key down; releases shortly after the ball stops.</summary>
    Hold,
    /// <summary>Each fixed amount of ball travel fires one key tap.</summary>
    Pulse,
    /// <summary>Ball displacement past an engage distance holds the key — like holding a joystick direction.</summary>
    Joystick,
}

/// <summary>Remappable mouse controls.</summary>
public enum MouseControl
{
    LeftButton,
    RightButton,
    MiddleButton,
    XButton1,
    XButton2,
    WheelUp,
    WheelDown,
    WheelTiltLeft,
    WheelTiltRight,
}

/// <summary>What a mapped button does.</summary>
public enum BindingAction
{
    None,
    /// <summary>Press/hold a keyboard key.</summary>
    Key,
    /// <summary>While held, switch to TargetLayer; on release, return to the previous layer.</summary>
    LayerShift,
    /// <summary>Press to switch to TargetLayer; press again to return to layer 1.</summary>
    LayerToggle,
    /// <summary>Press to advance to the next layer (wraps).</summary>
    LayerCycle,
}

public sealed class ButtonBinding
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public BindingAction Action { get; set; } = BindingAction.Key;

    /// <summary>Key name (KeyCatalog) when Action == Key.</summary>
    public string Key { get; set; } = "";

    /// <summary>Zero-based layer index for LayerShift/LayerToggle.</summary>
    public int TargetLayer { get; set; }
}

/// <summary>Where converted ball movement goes.</summary>
public enum MovementOutput
{
    /// <summary>Keyboard keys (WASD by default).</summary>
    Keys,
    /// <summary>Left stick of a virtual Xbox 360 gamepad (ViGEmBus).</summary>
    LeftStick,
    /// <summary>Right stick of a virtual Xbox 360 gamepad (ViGEmBus).</summary>
    RightStick,
}

public sealed class MovementConfig
{
    public bool Enabled { get; set; } = false;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MovementMode Mode { get; set; } = MovementMode.Hold;

    [JsonConverter(typeof(JsonStringEnumConverter))]
    public MovementOutput Output { get; set; } = MovementOutput.Keys;

    /// <summary>Velocity (counts per 8 ms tick, beyond the deadzone) for full stick deflection (stick output, Hold/Pulse modes).</summary>
    public double StickSensitivity { get; set; } = 8.0;

    /// <summary>Counts per 8 ms tick below which the ball is considered stopped (Hold mode).</summary>
    public double Deadzone { get; set; } = 2.0;

    /// <summary>Number of 8 ms ticks to average when estimating ball velocity (Hold mode).</summary>
    public int Smoothing { get; set; } = 3;

    /// <summary>How long after the ball stops before keys release, in ms (Hold mode).</summary>
    public int ReleaseDelayMs { get; set; } = 60;

    /// <summary>Ball travel (counts) per key tap (Pulse mode).</summary>
    public int PulseDistance { get; set; } = 60;

    /// <summary>Ball displacement (counts) at which a direction key engages (Joystick mode).</summary>
    public int EngageDistance { get; set; } = 100;

    public bool InvertX { get; set; }
    public bool InvertY { get; set; }

    /// <summary>Block the trackball from moving the Windows cursor while remapping.</summary>
    public bool BlockPointer { get; set; } = true;

    // Key names resolved through KeyCatalog. Defaults: WASD.
    public string KeyUp { get; set; } = "W";
    public string KeyDown { get; set; } = "S";
    public string KeyLeft { get; set; } = "A";
    public string KeyRight { get; set; } = "D";

    public MovementConfig Clone() => (MovementConfig)MemberwiseClone();
}

/// <summary>One parallel configuration for a device. A profile owns one or more layers.</summary>
public sealed class LayerConfig
{
    public string Name { get; set; } = "Layer 1";
    public MovementConfig Movement { get; set; } = new();
    public Dictionary<MouseControl, ButtonBinding> Bindings { get; set; } = new();
}

public sealed class DeviceProfile
{
    /// <summary>Stable raw-input interface path used as the device identity.</summary>
    public string DevicePath { get; set; } = "";
    public string DisplayName { get; set; } = "";

    /// <summary>Master switch for this device.</summary>
    public bool Enabled { get; set; } = false;

    public List<LayerConfig> Layers { get; set; } = new();

    // ---- v0.1 legacy fields, kept only so old configs still deserialize ----
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MovementConfig? Movement { get; set; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<MouseControl, string>? ButtonMap { get; set; }

    /// <summary>Ensure at least one layer exists; migrate v0.1 flat config into layer 1.</summary>
    public void EnsureLayers()
    {
        if (Layers.Count == 0)
        {
            var layer = new LayerConfig { Name = "Layer 1" };
            if (Movement != null) layer.Movement = Movement;
            if (ButtonMap != null)
                foreach (var (control, key) in ButtonMap)
                    if (!string.IsNullOrEmpty(key))
                        layer.Bindings[control] = new ButtonBinding { Action = BindingAction.Key, Key = key };
            Layers.Add(layer);
        }
        Movement = null;
        ButtonMap = null;
        for (int i = 0; i < Layers.Count; i++)
            if (string.IsNullOrWhiteSpace(Layers[i].Name))
                Layers[i].Name = $"Layer {i + 1}";
    }
}

public sealed class AppSettings
{
    public bool MasterEnabled { get; set; } = true;

    /// <summary>Global toggle hotkey (an F-key name, e.g. "F8").</summary>
    public string ToggleHotkey { get; set; } = "F8";

    public List<DeviceProfile> Devices { get; set; } = new();

    private readonly object _profilesLock = new();

    /// <summary>Thread-safe: called from both the UI thread and engine threads (hot-plug).</summary>
    public DeviceProfile GetOrCreateProfile(string devicePath, string displayName)
    {
        lock (_profilesLock)
        {
            var p = Devices.Find(d => string.Equals(d.DevicePath, devicePath, StringComparison.OrdinalIgnoreCase));
            if (p == null)
            {
                p = new DeviceProfile { DevicePath = devicePath, DisplayName = displayName };
                Devices.Add(p);
            }
            else if (!string.IsNullOrEmpty(displayName))
            {
                p.DisplayName = displayName;
            }
            p.EnsureLayers();
            return p;
        }
    }
}

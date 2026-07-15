using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using TrackballRemap.Config;
using TrackballRemap.Core;
using static TrackballRemap.Interop.NativeMethods;

namespace TrackballRemap;

public partial class MainWindow : Window
{
    private const int HotkeyId = 0xB001;

    private readonly AppSettings _settings;
    private readonly RemapEngine _engine;
    private readonly ObservableCollection<DeviceRow> _rows = new();
    private readonly ConcurrentDictionary<string, long> _lastActivity = new();
    private readonly DispatcherTimer _uiTimer;

    private bool _loading = true;
    private DeviceRow? _selected;
    private int _layerIndex;
    private volatile string _liveText = "";
    private TrayIcon? _tray;

    private static readonly string[] HotkeyChoices = { "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12" };

    public MainWindow()
    {
        InitializeComponent();

        _settings = ConfigStore.Load();
        _engine = new RemapEngine(_settings);
        _engine.DevicesChanged += () => Dispatcher.BeginInvoke(BuildDeviceRows);
        _engine.Activity += OnEngineActivity;

        // Populate static combos.
        HotkeyCombo.ItemsSource = HotkeyChoices;
        HotkeyCombo.SelectedItem = HotkeyChoices.Contains(_settings.ToggleHotkey)
            ? _settings.ToggleHotkey : "F8";
        OutputCombo.ItemsSource = new[]
        {
            "Keyboard keys (WASD)",
            "Gamepad — left stick",
            "Gamepad — right stick",
        };
        ModeCombo.ItemsSource = new[]
        {
            "Hold while rolling",
            "Pulse per distance",
            "Joystick — hold past distance",
        };
        foreach (var combo in new[] { KeyUpCombo, KeyDownCombo, KeyLeftCombo, KeyRightCombo })
            combo.ItemsSource = KeyCatalog.Names;

        DeviceList.ItemsSource = _rows;
        MasterSwitch.IsChecked = _settings.MasterEnabled;

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _uiTimer.Tick += UiTimer_Tick;
        _uiTimer.Start();

        SettingsPanel.IsEnabled = false;
        _loading = false;
    }

    // ------------------------------------------------------------------
    // Window lifecycle
    // ------------------------------------------------------------------
    private void Window_SourceInitialized(object sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;

        int dark = 1;
        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, sizeof(int));

        HwndSource.FromHwnd(hwnd)?.AddHook(WndProc);
        RegisterToggleHotkey();

        _engine.Start();
        BuildDeviceRows();
        UpdateStatusHeader();

        BackendText.Text = _engine.DriverActive
            ? "✔ Kernel driver active — blocking and remapping are invisible to games (raw input fully filtered; keys injected at driver level)."
            : "⚠ Kernel driver not installed — games that read raw input directly (e.g. Overwatch) can still see remapped devices. Fix: in the 'driver' folder next to the exe, run install-interception.exe /install from an ADMIN command prompt, reboot, and restart this app.";
        BackendText.Foreground = (System.Windows.Media.Brush)FindResource(
            _engine.DriverActive ? "SuccessBrush" : "DangerBrush");

        _tray = new TrayIcon(
            onOpen: () => { Show(); WindowState = WindowState.Normal; Activate(); },
            onToggle: () => Dispatcher.BeginInvoke(() => MasterSwitch.IsChecked = !(MasterSwitch.IsChecked ?? false)),
            onExit: () => { Close(); });
        _tray.SetEnabled(_engine.MasterEnabled);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            MasterSwitch.IsChecked = !(MasterSwitch.IsChecked ?? false);
            handled = true;
        }
        return IntPtr.Zero;
    }

    private void RegisterToggleHotkey()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        UnregisterHotKey(hwnd, HotkeyId);
        int idx = Array.IndexOf(HotkeyChoices, _settings.ToggleHotkey);
        uint vk = (uint)(0x74 + (idx < 0 ? 3 : idx)); // F5=0x74 ... F12=0x7B
        RegisterHotKey(hwnd, HotkeyId, MOD_NONE, vk);
    }

    private void Window_StateChanged(object sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized)
        {
            Hide();
            _tray?.ShowBalloonOnce("Trackball Remap is still running here. Double-click to reopen.");
        }
    }

    private void Window_Closing(object sender, CancelEventArgs e)
    {
        ConfigStore.Save(_settings);
        _uiTimer.Stop();
        _tray?.Dispose();
        _engine.Dispose();
    }

    // ------------------------------------------------------------------
    // Device list
    // ------------------------------------------------------------------
    private void BuildDeviceRows()
    {
        string? selectedPath = _selected?.Info.Path;
        _rows.Clear();
        foreach (var dev in _engine.Devices)
        {
            var profile = _settings.GetOrCreateProfile(dev.Path, dev.FriendlyName);
            _rows.Add(new DeviceRow(dev, profile));
        }
        var again = _rows.FirstOrDefault(r => r.Info.Path == selectedPath) ?? _rows.FirstOrDefault();
        DeviceList.SelectedItem = again;
    }

    private void DeviceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var newSel = DeviceList.SelectedItem as DeviceRow;
        if (newSel?.Info.Path != _selected?.Info.Path)
            _layerIndex = 0;
        _selected = newSel;
        LoadProfileIntoUi();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => _engine.RefreshDevices();

    // ------------------------------------------------------------------
    // Layers
    // ------------------------------------------------------------------
    private LayerConfig? CurrentLayer
    {
        get
        {
            if (_selected == null) return null;
            var layers = _selected.Profile.Layers;
            if (layers.Count == 0) return null;
            _layerIndex = Math.Clamp(_layerIndex, 0, layers.Count - 1);
            return layers[_layerIndex];
        }
    }

    private void ReloadLayerCombo()
    {
        var layers = _selected?.Profile.Layers ?? new List<LayerConfig>();
        LayerCombo.ItemsSource = layers.Select((l, i) => $"{i + 1}: {l.Name}").ToList();
        _layerIndex = Math.Clamp(_layerIndex, 0, Math.Max(0, layers.Count - 1));
        LayerCombo.SelectedIndex = _layerIndex;
        RemoveLayerBtn.IsEnabled = layers.Count > 1;
    }

    private void LayerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _selected == null || LayerCombo.SelectedIndex < 0) return;
        _layerIndex = LayerCombo.SelectedIndex;
        LoadProfileIntoUi();
    }

    private void AddLayer_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        var layers = _selected.Profile.Layers;
        layers.Add(new LayerConfig { Name = $"Layer {layers.Count + 1}" });
        _layerIndex = layers.Count - 1;
        ApplyChanges();
        LoadProfileIntoUi();
    }

    private void RemoveLayer_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        var layers = _selected.Profile.Layers;
        if (layers.Count <= 1) return;
        layers.RemoveAt(_layerIndex);
        for (int i = 0; i < layers.Count; i++)
            if (layers[i].Name.StartsWith("Layer ", StringComparison.Ordinal))
                layers[i].Name = $"Layer {i + 1}";
        _layerIndex = Math.Clamp(_layerIndex, 0, layers.Count - 1);
        ApplyChanges();
        LoadProfileIntoUi();
    }

    // ------------------------------------------------------------------
    // Profile <-> UI
    // ------------------------------------------------------------------
    private void LoadProfileIntoUi()
    {
        _loading = true;
        try
        {
            if (_selected == null || CurrentLayer == null)
            {
                SettingsPanel.IsEnabled = false;
                SelDeviceName.Text = "No device selected";
                SelDeviceLive.Text = "";
                ButtonRows.Items.Clear();
                return;
            }

            SettingsPanel.IsEnabled = true;
            var p = _selected.Profile;
            var layer = CurrentLayer;
            var m = layer.Movement;

            SelDeviceName.Text = _selected.Name;
            DeviceSwitch.IsChecked = p.Enabled;
            ReloadLayerCombo();

            MovementSwitch.IsChecked = m.Enabled;
            OutputCombo.SelectedIndex = m.Output switch
            {
                MovementOutput.LeftStick => 1,
                MovementOutput.RightStick => 2,
                _ => 0,
            };
            ModeCombo.SelectedIndex = m.Mode switch
            {
                MovementMode.Pulse => 1,
                MovementMode.Joystick => 2,
                _ => 0,
            };
            KeyUpCombo.SelectedItem = Normalize(m.KeyUp);
            KeyDownCombo.SelectedItem = Normalize(m.KeyDown);
            KeyLeftCombo.SelectedItem = Normalize(m.KeyLeft);
            KeyRightCombo.SelectedItem = Normalize(m.KeyRight);
            InvertX.IsChecked = m.InvertX;
            InvertY.IsChecked = m.InvertY;
            BlockPointer.IsChecked = m.BlockPointer;
            DeadzoneSlider.Value = m.Deadzone;
            SmoothingSlider.Value = m.Smoothing;
            ReleaseSlider.Value = m.ReleaseDelayMs;
            PulseSlider.Value = m.PulseDistance;
            EngageSlider.Value = m.EngageDistance;
            StickSensSlider.Value = m.StickSensitivity;

            BuildButtonRows(p, layer);
            UpdateSliderLabels();
            UpdateMovementDetailState();
        }
        finally
        {
            _loading = false;
        }
    }

    private static string Normalize(string keyName) =>
        KeyCatalog.Names.FirstOrDefault(n => string.Equals(n, keyName, StringComparison.OrdinalIgnoreCase))
        ?? KeyCatalog.None;

    // ------------------------------------------------------------------
    // Button binding rows
    // ------------------------------------------------------------------
    private sealed class BindingChoice
    {
        public required string Label { get; init; }
        public BindingAction Action { get; init; }
        public string Key { get; init; } = "";
        public int TargetLayer { get; init; }
        public override string ToString() => Label;
    }

    private static readonly (MouseControl Control, string Label, bool IsWheel)[] ButtonDefs =
    {
        (MouseControl.LeftButton, "Left button", false),
        (MouseControl.RightButton, "Right button", false),
        (MouseControl.MiddleButton, "Middle button", false),
        (MouseControl.XButton1, "Back (X1)", false),
        (MouseControl.XButton2, "Forward (X2)", false),
        (MouseControl.WheelUp, "Wheel up", true),
        (MouseControl.WheelDown, "Wheel down", true),
        (MouseControl.WheelTiltLeft, "Wheel tilt left", true),
        (MouseControl.WheelTiltRight, "Wheel tilt right", true),
    };

    private List<BindingChoice> BuildChoices(bool isWheel)
    {
        var choices = new List<BindingChoice>
        {
            new() { Label = KeyCatalog.None, Action = BindingAction.None },
        };

        var layers = _selected!.Profile.Layers;
        for (int i = 0; i < layers.Count; i++)
        {
            if (!isWheel)
                choices.Add(new BindingChoice
                {
                    Label = $"Hold → {i + 1}: {layers[i].Name}",
                    Action = BindingAction.LayerShift,
                    TargetLayer = i,
                });
            choices.Add(new BindingChoice
            {
                Label = $"Toggle → {i + 1}: {layers[i].Name}",
                Action = BindingAction.LayerToggle,
                TargetLayer = i,
            });
        }
        if (layers.Count > 1)
            choices.Add(new BindingChoice { Label = "Cycle layers", Action = BindingAction.LayerCycle });

        foreach (var name in KeyCatalog.Names)
            if (name != KeyCatalog.None)
                choices.Add(new BindingChoice { Label = name, Action = BindingAction.Key, Key = name });

        return choices;
    }

    private static BindingChoice FindChoice(List<BindingChoice> choices, ButtonBinding? binding)
    {
        if (binding == null || binding.Action == BindingAction.None)
            return choices[0];
        foreach (var c in choices)
        {
            if (c.Action != binding.Action) continue;
            switch (c.Action)
            {
                case BindingAction.Key:
                    if (string.Equals(c.Key, binding.Key, StringComparison.OrdinalIgnoreCase)) return c;
                    break;
                case BindingAction.LayerShift:
                case BindingAction.LayerToggle:
                    if (c.TargetLayer == binding.TargetLayer) return c;
                    break;
                case BindingAction.LayerCycle:
                    return c;
            }
        }
        return choices[0];
    }

    private void BuildButtonRows(DeviceProfile profile, LayerConfig layer)
    {
        ButtonRows.Items.Clear();
        foreach (var (control, label, isWheel) in ButtonDefs)
        {
            var text = new TextBlock
            {
                Text = label,
                Width = 105,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (System.Windows.Media.Brush)FindResource("TextDimBrush"),
                FontSize = 12,
            };
            var choices = BuildChoices(isWheel);
            layer.Bindings.TryGetValue(control, out var binding);
            var combo = new ComboBox
            {
                Width = 170,
                ItemsSource = choices,
                SelectedItem = FindChoice(choices, binding),
                Tag = control,
            };
            combo.SelectionChanged += ButtonMap_Changed;

            var row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(0, 4, 24, 4),
            };
            row.Children.Add(text);
            row.Children.Add(combo);
            ButtonRows.Items.Add(row);
        }
    }

    private void ButtonMap_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _selected == null || CurrentLayer == null) return;
        var combo = (ComboBox)sender;
        var control = (MouseControl)combo.Tag;
        if (combo.SelectedItem is not BindingChoice choice) return;

        if (choice.Action == BindingAction.None)
            CurrentLayer.Bindings.Remove(control);
        else
            CurrentLayer.Bindings[control] = new ButtonBinding
            {
                Action = choice.Action,
                Key = choice.Key,
                TargetLayer = choice.TargetLayer,
            };

        ApplyChanges();
    }

    // ------------------------------------------------------------------
    // Setting changes
    // ------------------------------------------------------------------
    private void DeviceSwitch_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _selected == null) return;
        _selected.Profile.Enabled = DeviceSwitch.IsChecked ?? false;
        _selected.RefreshBadge();
        ApplyChanges();
    }

    private void Movement_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading || _selected == null || CurrentLayer == null) return;
        var m = CurrentLayer.Movement;

        m.Enabled = MovementSwitch.IsChecked ?? false;
        m.Output = OutputCombo.SelectedIndex switch
        {
            1 => MovementOutput.LeftStick,
            2 => MovementOutput.RightStick,
            _ => MovementOutput.Keys,
        };
        m.Mode = ModeCombo.SelectedIndex switch
        {
            1 => MovementMode.Pulse,
            2 => MovementMode.Joystick,
            _ => MovementMode.Hold,
        };
        m.KeyUp = KeyUpCombo.SelectedItem as string ?? "W";
        m.KeyDown = KeyDownCombo.SelectedItem as string ?? "S";
        m.KeyLeft = KeyLeftCombo.SelectedItem as string ?? "A";
        m.KeyRight = KeyRightCombo.SelectedItem as string ?? "D";
        m.InvertX = InvertX.IsChecked ?? false;
        m.InvertY = InvertY.IsChecked ?? false;
        m.BlockPointer = BlockPointer.IsChecked ?? true;
        m.Deadzone = Math.Round(DeadzoneSlider.Value, 1);
        m.Smoothing = (int)SmoothingSlider.Value;
        m.ReleaseDelayMs = (int)ReleaseSlider.Value;
        m.PulseDistance = (int)PulseSlider.Value;
        m.EngageDistance = (int)EngageSlider.Value;
        m.StickSensitivity = Math.Round(StickSensSlider.Value, 1);

        UpdateSliderLabels();
        UpdateMovementDetailState();
        ApplyChanges();
    }

    // Slider ValueChanged has a different signature; forward it.
    private void Movement_Changed(object sender, RoutedPropertyChangedEventArgs<double> e) =>
        Movement_Changed(sender, (RoutedEventArgs)e);

    private void UpdateSliderLabels()
    {
        DeadzoneVal.Text = DeadzoneSlider.Value.ToString("0.0");
        SmoothingVal.Text = ((int)SmoothingSlider.Value).ToString() + " ticks";
        ReleaseVal.Text = ((int)ReleaseSlider.Value).ToString() + " ms";
        PulseVal.Text = ((int)PulseSlider.Value).ToString() + " counts";
        EngageVal.Text = ((int)EngageSlider.Value).ToString() + " counts";
        StickSensVal.Text = StickSensSlider.Value.ToString("0.0") + " counts/tick";
    }

    private void UpdateMovementDetailState()
    {
        MovementDetails.IsEnabled = MovementSwitch.IsChecked ?? false;

        bool stick = OutputCombo.SelectedIndex > 0;
        // Direction keys only apply to keyboard output.
        DirKeysLabel.Opacity = stick ? 0.4 : 1.0;
        DirKeysGrid.IsEnabled = !stick;
        DirKeysGrid.Opacity = stick ? 0.4 : 1.0;

        UpdateGamepadStatusText(stick);
    }

    private void UpdateGamepadStatusText(bool stickSelected)
    {
        if (!stickSelected)
        {
            GamepadStatusText.Text = "";
            return;
        }
        string? status = _engine.GamepadStatus;
        if (status == null)
        {
            GamepadStatusText.Text = "Virtual gamepad starts when this device is enabled.";
            GamepadStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextDimBrush");
        }
        else
        {
            GamepadStatusText.Text = _engine.GamepadAvailable
                ? "✔ " + status
                : "⚠ " + status + " — install ViGEmBus (see driver folder notes), then restart this app.";
            GamepadStatusText.Foreground = (System.Windows.Media.Brush)FindResource(
                _engine.GamepadAvailable ? "SuccessBrush" : "DangerBrush");
        }
    }

    private void MasterSwitch_Changed(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _engine.MasterEnabled = MasterSwitch.IsChecked ?? false;
        UpdateStatusHeader();
        ConfigStore.Save(_settings);
        _tray?.SetEnabled(_engine.MasterEnabled);
    }

    private void HotkeyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        _settings.ToggleHotkey = HotkeyCombo.SelectedItem as string ?? "F8";
        RegisterToggleHotkey();
        ConfigStore.Save(_settings);
    }

    private void ApplyChanges()
    {
        _engine.RebuildRuntimes();
        ConfigStore.Save(_settings);
        // The virtual pad may have just been created; refresh its status line.
        if (!_loading)
            UpdateGamepadStatusText(OutputCombo.SelectedIndex > 0);
    }

    private void UpdateStatusHeader()
    {
        bool on = _engine.MasterEnabled;
        StatusDot.Fill = (System.Windows.Media.Brush)FindResource(on ? "SuccessBrush" : "DangerBrush");
        StatusText.Text = on
            ? $"Active — press {_settings.ToggleHotkey} to suspend"
            : $"Suspended — press {_settings.ToggleHotkey} to resume";
    }

    // ------------------------------------------------------------------
    // Live activity feed
    // ------------------------------------------------------------------
    private void OnEngineActivity(ActivitySample s)
    {
        _lastActivity[s.DevicePath] = Environment.TickCount64;
        if (_selected != null && s.DevicePath == _selected.Info.Path && (s.Dx != 0 || s.Dy != 0))
            _liveText = $"Live input:  X {s.Dx:+0;-0;0}   Y {s.Dy:+0;-0;0}";
    }

    private void UiTimer_Tick(object? sender, EventArgs e)
    {
        long now = Environment.TickCount64;
        foreach (var row in _rows)
        {
            bool active = _lastActivity.TryGetValue(row.Info.Path, out long t) && now - t < 200;
            row.SetActive(active);
        }

        if (_selected == null) return;

        string layerSuffix = "";
        if (_engine.TryGetActiveLayer(_selected.Info.Path, out int li, out string ln) &&
            _selected.Profile.Layers.Count > 1)
            layerSuffix = $"    ·    Active: {li + 1}: {ln}";

        if (_lastActivity.TryGetValue(_selected.Info.Path, out long ts) && now - ts < 400)
            SelDeviceLive.Text = _liveText + layerSuffix;
        else
            SelDeviceLive.Text = (_liveText.Length > 0 ? "Live input:  (idle)" : "") + layerSuffix;
    }
}

/// <summary>Row view-model for the device list.</summary>
public sealed class DeviceRow : INotifyPropertyChanged
{
    public DeviceInfo Info { get; }
    public DeviceProfile Profile { get; }

    private double _activityOpacity = 0.15;

    public DeviceRow(DeviceInfo info, DeviceProfile profile)
    {
        Info = info;
        Profile = profile;
    }

    public string Name => Info.FriendlyName;
    public string Detail
    {
        get
        {
            var p = Info.Path;
            int i = p.IndexOf("VID_", StringComparison.OrdinalIgnoreCase);
            return i >= 0 ? p[i..Math.Min(p.Length, i + 17)] : p;
        }
    }

    public double ActivityOpacity
    {
        get => _activityOpacity;
        private set { _activityOpacity = value; OnChanged(nameof(ActivityOpacity)); }
    }

    public Visibility BadgeVisibility => Profile.Enabled ? Visibility.Visible : Visibility.Collapsed;

    public void SetActive(bool active) => ActivityOpacity = active ? 1.0 : 0.15;
    public void RefreshBadge() => OnChanged(nameof(BadgeVisibility));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

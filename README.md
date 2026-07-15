# Trackball Remap

📄 **[Project page](https://leanmeandean.github.io/trackball-remap/)**

Convert a trackball's ball movement into WASD (or any) key presses, and remap its
buttons and scroll wheel to keyboard keys — per device, driver-free, built for gaming.

Point a spare trackball at movement duty while your main mouse keeps aiming: each
pointing device gets its own profile and only the devices you enable are remapped.

**Also an ergonomic alternative.** Standard WASD keeps fingers flexed on a keyboard;
standard mouse aiming asks the wrist to extend and pronate repeatedly — both are
common aggravators for wrist/hand strain, including carpal tunnel syndrome. A
trackball lets you roll the ball with a stationary, relaxed hand instead, and this
app is what lets that same trackball also cover movement keys and gamepad input —
so you're not forced back onto a keyboard or mouse for the parts a trackball can't
normally reach. (General ergonomic information, not medical advice — talk to a
doctor or occupational therapist about a diagnosed condition.)

## Features

- **Ball → keys**: rolling the ball presses W/A/S/D (fully rebindable), with three feels:
  - **Hold while rolling** — keys stay down while the ball moves; great for continuous
    movement in shooters/action games. Tunable deadzone, smoothing, and release delay.
  - **Pulse per distance** — one key tap per set amount of ball travel; great for
    menus, inventory, or turn-based games.
  - **Joystick (hold past distance)** — roll the ball past an engage distance and the
    key HOLDS even with the ball at rest, like holding a stick or d-pad direction;
    roll back toward center to release. Tunable engage distance with hysteresis.
- **Ball → gamepad stick** (per layer, toggleable vs keys): movement drives the left
  or right stick of a virtual Xbox 360 controller (requires the free ViGEmBus driver).
  *Hold* mode = velocity-based deflection (recenters when the ball rests); *Joystick*
  mode = position-based (the stick stays where you rolled it). Tunable sensitivity.
- **Layers**: each device holds any number of parallel configurations (movement +
  all button mappings). Bind a button to *Hold → layer* (shift: instant while held,
  returns on release), *Toggle → layer*, or *Cycle layers* to switch in-game.
  Movement state resets on every switch.
- **Buttons & wheel → keys**: left/right/middle/back/forward buttons, wheel up/down,
  and wheel tilt each map to any keyboard key. Mapped controls stop performing their
  normal mouse action; unmapped controls pass through untouched.
- **Per-device**: every mouse/trackball is detected individually (hot-plug aware) and
  remapped independently. Roll a ball and its row lights up so you can tell devices apart.
- **Cursor blocking**: a remapped trackball stops moving the Windows cursor (toggleable).
- **Global hotkey** (default **F8**): instantly suspend/resume all remapping — your
  escape hatch if you ever lose cursor control.
- **Tray app**: minimizes to the system tray and keeps working.
- Profiles save automatically to `%AppData%\TrackballRemap\config.json`.

## How it works (driver-free)

- **Raw Input API** identifies which physical device produced every movement/click
  and feeds the remap engine (this is also how it tells two mice apart).
- A **low-level mouse hook** blocks the original input of remapped devices. Cursor
  movement uses *exclusive capture*: when any device's pointer is blocked, ALL
  hardware cursor motion is swallowed and movement from allowed devices is
  re-injected — so a blocked trackball can never leak cursor movement, even while
  another mouse moves simultaneously. Buttons/wheel are correlated per event kind
  in FIFO order.
- **SendInput with hardware scan codes** injects the resulting key presses, which is
  what DirectInput/raw-input games expect.
- A 125 Hz engine clock converts ball velocity to key state; hook processing is
  lock-free reads only, so added input latency is effectively zero.

No kernel driver, nothing to install, no reboot.

## Running

1. Run `TrackballRemap.exe` (self-contained; no .NET install needed).
2. Select your trackball in the device list (roll the ball — its row lights up).
3. Flip **Remap this device** on, enable **Ball movement → keys**, tune to taste.
4. Press **F8** (configurable) any time to suspend/resume everything.

### Gaming notes

- **Elevated games**: if a game runs as administrator, run Trackball Remap as
  administrator too, or Windows silently ignores the injected keys.
- **Games that read "raw input" for aiming** may still see the blocked ball motion
  (raw input is delivered to apps below the level a user-mode hook can block).
  If your aim drifts while rolling the ball, switch the game's mouse input to
  "direct"/non-raw in its settings. A kernel-driver backend (Interception) that
  removes this caveat is on the roadmap.
- **Gamepad output** needs the ViGEmBus driver (free, one-time install + reboot):
  https://github.com/nefarius/ViGEmBus/releases — grab the latest x64 setup exe.
- **Anti-cheat**: injected input is regular SendInput — fine for the vast majority
  of games, but a few competitive anti-cheats ignore or flag injected input. Use
  good judgment in ranked/competitive titles.

## Building from source

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```
cd src/TrackballRemap
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true
```

The exe lands in `bin/Release/net8.0-windows/win-x64/publish/`.

## Roadmap

- Keyboard-to-keyboard remapping
- Gamepad buttons/triggers as button-mapping targets
- Profiles per game (auto-switch on foreground window)
- macOS equivalent

## Project layout

```
src/TrackballRemap/
  Interop/NativeMethods.cs   Win32 P/Invoke surface
  Core/RawInputListener.cs   WM_INPUT listener thread (device-tagged input)
  Core/MouseHook.cs          WH_MOUSE_LL blocking hook thread
  Core/EventCorrelator.cs    raw-input <-> hook event matching (per-kind FIFO)
  Core/RemapEngine.cs        orchestrator; per-device runtimes; block decisions
  Core/MovementEngine.cs     ball velocity -> key state (Hold & Pulse modes)
  Core/KeyInjector.cs        SendInput scan-code injection, ref-counted
  Core/KeyCatalog.cs         key name <-> virtual-key table
  Core/DeviceInfo.cs         device enumeration + friendly names
  Config/                    JSON settings models + store
  MainWindow.*               UI (dark, Windows-11 styled)
  Themes/Dark.xaml           control styles
  TrayIcon.cs                system tray integration
```

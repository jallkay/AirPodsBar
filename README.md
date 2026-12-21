# AirPodsBar: AirPods Pro 3 on Windows, with iPhone ⇄ PC switching

One small tray app for Windows 11. It needs no driver, no Test Mode and no Python; admin is needed once, only for the optional AirPods-mic switching.

## What it does
- **Tray icon.** The coloured dot shows where the AirPods are: green = this PC, blue = in use on the iPhone or another device, grey = in the case or not nearby. Hover for battery levels.
- **Glass popup, bottom-right.** Shows left, right and case battery, charging, and which buds are in your ears. It appears when the AirPods connect to or leave the PC and when you open the case nearby. Click the tray icon to open it any time.
- **In-ear popups:** putting a bud in or taking it out flashes the card for about 4.5 s, e.g. "Left AirPod in · on your iPhone".
- **Liquid Glass ([Glass.cs](Glass.cs)):** the screen behind the card is captured (the card itself is excluded), blurred, bent at the rim like a lens with slight colour fringing, then given a bright highlight along the edge, 30 px corners and a soft shadow. The tint switches between light and dark to match the background. Side effect: the card doesn't show up in screenshots or screen shares.
- **Use on this PC / Send back to iPhone.** Available as a button, with **Ctrl+Alt+A**, from the tray menu, or from a terminal:
  `AirPodsBar connect | disconnect | toggle | status`. If a switch doesn't happen within 15 s, the card says "Couldn't connect".
- **Case open:** the card stays up while the lid is open (up to 90 s) and goes when you close it, like an iPhone.
- **Low battery:** a card at 20% and 10% while a bud is in your ear. The tray can show the lowest bud's battery instead of the buds icon (tray → "Show battery in the tray icon").
- **Full-screen apps:** no automatic popups while a game, video or presentation is full-screen.
- **Auto-switch** (toggle it in the popup or the tray menu):
  - The PC *starts* playing sound for 1.5 s and a bud is in your ear → the PC takes the AirPods.
  - The PC is silent for 60 s → it hands them back. You can change this under *Hand back after silence*.
  - The AirPods connect to the PC on their own (e.g. you lift them out and the PC was the last device) → handed back after 20 s if the PC stays silent.
  - The iPhone takes them back while the PC is playing → the PC backs off until the next fresh playback.
  - Never while your iPhone is on a call: the AirPods' broadcast says whether their current device is idle, playing music or on a call.
  - If you take them by hand, the PC keeps them: no automatic hand-back until you send them back or put them in the case.

## Build / install
1. Pair the AirPods with Windows (Settings > Bluetooth & devices).
2. `build.cmd`: compiles `AirPodsBar.cs`, `Glass.cs` and `Audio.cs` with the C# compiler that ships with Windows (no SDK needed). Also build `hfp.exe`:
   `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe /platform:x64 /out:hfp.exe hfp.cs`
3. `install-startup.ps1 [-Mac A1B2C3D4E5F6]`: copies the app to `%USERPROFILE%\.airpods-autoswitch\app`, adds an `AirPods` shortcut to the Startup folder and launches it. Without `-Mac` it uses the AirPods already configured, else the first paired AirPods it finds (it lists them if there are several).
4. Optional, for the AirPods mic: run `setup-handsfree.ps1` once from an elevated PowerShell.
- Settings are in `settings.txt` next to the exe: `mac`, `model`, `auto`, `release_after`, `min_rssi`, `ear_pause`, `hands_free`, `call_apps`, `fingerprint` (your AirPods' last battery levels, used to tell them apart from other people's), and `ignore=Spotify,chrome` for apps that shouldn't trigger a take, `ear_pause_mode=one|both`, `tray_battery=0|1`.
- Tested with AirPods Pro 3 on Windows 11 (build 26300) with an Intel AX211. Other models should work (the model id comes from the pairing), but aren't tested.
- Log: `airpodsbar.log` next to the exe (tray → Open log).
- Uninstall: tray → Quit, delete `AirPods` from `shell:startup`, delete `%USERPROFILE%\.airpods-autoswitch`.

## How it works
- **Battery, in-ear, lid:** the AirPods' BLE "proximity pairing" broadcast (Apple type 0x07, model 0x2027). Batteries are in 10% steps, and the case only reports while a bud is in it or the lid is open.
- **Connect / disconnect:** `KSPROPERTY_ONESHOT_RECONNECT` / `_DISCONNECT` sent to every Bluetooth audio KS filter of the AirPods (stereo, and the call link when hands-free is on). The filters are found with cfgmgr32 and matched by device container, so it works in any Windows language.
- **"Is the PC playing?":** Core Audio session peak meters, ignoring system sounds.
- **Which buds are where:** when the buds are apart each one broadcasts, and each one's report about the *other* bud is stale, so every bud is trusted only about itself. Other people's AirPods (or your second pair) are filtered out by:
  - matching bud and case battery levels;
  - physical consistency: another device can't claim a bud is in the case while that bud keeps saying it's in your ear;
  - re-learning: for 10 s after the AirPods connect to this PC the strongest pair nearby is taken as yours, and a case opened right next to the PC is taken as yours if yours have been out of sight.
- **Sound output:** the AirPods' stereo endpoint is found by container id and made the default with `IPolicyConfig`; endpoint notifications (`IMMNotificationClient`) say when it appears or goes.
- **Pause / resume:** Windows' global media session controls (`GlobalSystemMediaTransportControlsSessionManager`).
- **Call detection:** active Core Audio *capture* sessions, matched against `call_apps`.
- **Hands-free on/off:** `BluetoothSetServiceState` for the Hands-Free service (`0000111E`), run by `hfp.exe` from scheduled tasks.

`btaudio.exe` (`btaudio.cs`) is the earlier command-line version: `take-airpods.cmd <MAC>` and `give-back.cmd <MAC>` still work. `legacy/` holds the first Python prototype.

## Sound output, pausing and hands-free
- When the AirPods' stereo output comes up on this PC it becomes the Windows default. Until then the
  speakers are muted (max 35 s). Anything started meanwhile is paused, not resumed: press play once
  the tick shows. (An auto-switch take, which you started by pressing play, does carry on.)
- When the AirPods leave the PC, whatever is playing pauses (Windows media controls: browsers,
  Spotify, Media Player) and the speakers mute for 1.5 s, so nothing blasts out of the laptop.
- Taking a bud out of your ear while the PC plays through them pauses; putting it back resumes
  (tray: "Pause when you take AirPods out" → when either one comes out / only when both come out / never).
  Only what was paused is resumed, and not if you've pressed play or pause yourself in the meantime.
- Pressing "Use on this PC" never starts playback: anything playing is paused, the button shows a
  progress ring, then a green tick "Ready · press play".
- AirPods mic (hands-free) is automatic: it stays OFF normally, because with it on Windows waited
  ~22 s for the call link on every connect (off: ~2-3 s). When a call app (Teams, Zoom, WhatsApp,
  Discord, Slack, a browser for Meet, Citrix, ...) opens the mic while the AirPods are on this PC,
  hands-free is switched on (~4 s), the AirPods mic becomes the default mic, and it's switched off
  again 30 s after the call. The AirPods are never handed back during a call.
  Tray: "AirPods mic on this PC" -> Automatic for calls / Always / Never.
  settings.txt: hands_free=auto|on|off, call_apps=comma-separated process-name fragments.
- Switching hands-free needs admin, so setup-handsfree.ps1 (run once, elevated) creates two
  on-demand scheduled tasks, \AirPodsBar\HandsFree On / Off, that run hfp.exe. Remove them with
  `Unregister-ScheduledTask -TaskPath '\AirPodsBar\' -Confirm:$false`.

## Prior art and what's not possible without a driver
AirPodsDesktop, LibrePods, MagicPods, ToothTray and easy-handoff were all useful references.
Apple's own protocol (AAP, L2CAP PSM 0x1001) is what gives instant ear detection, noise control,
1% battery, and the "Moved to <device>" handoff. Windows has no user-mode L2CAP API, so it needs a
kernel driver (test-signed, so Secure Boot changes) or a USB/IP proxy for the Bluetooth radio.

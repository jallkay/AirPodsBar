# PodPC: AirPods automatic switching for Windows (iPhone ⇄ PC)

**Make AirPods work with a Windows PC the way they work with a Mac.** PodPC is a free, open-source
Windows 11 tray app that switches your AirPods between your iPhone and your PC automatically. It shows
AirPods battery, case and in-ear status in an Apple-style popup. With the optional protocol proxy it
also gets noise control, ear detection, 1% battery, and the iPhone's own **"Moved to Mac"** handover
banner. The basic app installs no drivers. No Test Mode, no BIOS or Secure Boot changes.

*PodPC was called AirPodsBar until December 2026. Old links redirect here.*

<p align="center">
  <img src="docs/images/popup-light.png" width="420" alt="PodPC popup on Windows: AirPods Pro battery for left, right and case, left AirPod out of the case">
  <img src="docs/images/popup-dark.png" width="420" alt="PodPC popup in dark mode: left AirPod in ear, Use on this PC button">
</p>

> Tested with **AirPods Pro 3** on **Windows 11** with an **Intel AX210** Bluetooth adapter and an iPhone.
> Other AirPods and adapters should work but aren't tested yet; reports are welcome in
> [Issues](../../issues).

**[Download the latest release](../../releases/latest)** · [How it works](#how-it-works) · [FAQ](#faq) · [The story: built in an afternoon with Claude Code](https://jallkay.github.io/PodPC/story.html)

---

## Why this exists

On a Mac, AirPods follow you: start a video and they move over, and your iPhone shows "Moved to Mac".
On Windows none of that happens. AirPods either stay stuck on the iPhone, or the laptop grabs them
every time it wakes up. You end up disconnecting them by hand in Bluetooth settings. Windows also
shows no battery for the case or each bud, has no noise-control switch, and doesn't pause when you
take an AirPod out.

PodPC fixes that.

## Features

| | Basic (no admin) | With the AAP proxy |
|---|:---:|:---:|
| Automatic switching: the PC takes the AirPods when it starts playing and you're wearing them | ✓ | ✓ |
| Gives them back to the iPhone, and backs off while the iPhone is on a call | ✓ (after silence) | ✓ (as soon as you play something on the iPhone) |
| Battery for left, right and case, charging, lid open, in-ear: Apple-style "Liquid Glass" popup | ✓ (10% steps) | ✓ (1% steps) |
| Popup when you open the case or take a bud out, like an iPhone | ✓ | ✓ |
| "Use on this PC" button, **Ctrl+Alt+A**, tray menu, command line | ✓ | ✓ |
| Sound output moves to the AirPods; nothing blasts out of the laptop speakers when they leave | ✓ | ✓ |
| Pause when you take an AirPod out, resume when you put it back | ✓ | ✓ (instant) |
| AirPods mic switched on only for calls (Teams, Zoom, Meet, Discord...) | ✓ | ✓ |
| Noise control on the card or with **Ctrl+Alt+N**: Noise Cancellation, Transparency, Adaptive, Off | | ✓ |
| **Smart listening:** adapts to the noise around you, and turns the sound down while you talk | | ✓ |
| Your iPhone shows **"Moved to Mac"** when the PC takes them | | ✓ |
| Take the AirPods in a few seconds (usually 2-5 s) without unpairing or opening Settings, and tell the iPhone | | ✓ |

## Install

### 1. The app (basic mode)

1. Pair your AirPods with Windows: *Settings › Bluetooth & devices › Add device*. Keep them paired
   with your iPhone too.
2. Download **PodPCSetup.exe** from the [latest release](../../releases/latest) and run it.
3. Pick your AirPods and what you want. The basic app needs no admin rights; the microphone and the
   Mac-style hand-over ask for permission once. If you had AirPodsBar, setup replaces it.

To remove it: *Settings › Apps › Installed apps › PodPC*.

Windows SmartScreen will probably warn you, because the file isn't signed, and some antivirus programs may flag
it. See [How do I know the download is safe?](#how-do-i-know-the-download-is-safe) before you choose
*More info › Run anyway*. You can also build it yourself: `build-setup.cmd` uses the C# compiler built into
Windows, so no SDK is needed. (The single-file download also needs [Inno Setup 6](https://jrsoftware.org/isinfo.php).)

Unattended: `PodPCSetup.exe /VERYSILENT /ARGS="--install --mic --handover"`. Add `--mac` to choose the AirPods, or
`--no-startup` to skip starting at sign-in.

### 2. The AAP proxy (optional: noise control, "Moved to Mac", fast switching)

This is the *Mac-style hand-over* box in setup. The commands below do the same by hand.

Windows doesn't let apps open the Bluetooth channel AirPods use for Apple's protocol (AAP). The proxy gets
around this without a driver of its own. It moves your Bluetooth radio to Windows' own Microsoft-signed WinUSB
driver and hands it back to Windows as a virtual adapter through [usbip-win2](https://github.com/vadimgrn/usbip-win2), whose two kernel drivers are
signed by Microsoft.
Everything else on Bluetooth keeps working. Only the AirPods link is touched.

```
winget install --id vadimgrn.usbip-win2
PodPCProxy.exe --status                 # read-only check: adapter, AirPods, usbip, self-tests
PodPCProxy.exe --install-service        # elevated; installs and starts the PodPCProxy service
```

It is built to be safely reversible:
- A backup of the original driver is made before anything changes.
- The radio goes back to its own driver on every stop: uninstall, crash, shutdown, or a power cut.
- `PodPCProxy.exe --uninstall-service` removes it completely.
- `PodPCProxy.exe --restore-bluetooth` is an emergency restore.

Requirements: one USB Bluetooth adapter. Most laptops' built-in Intel and Realtek Wi-Fi/Bluetooth cards
are USB inside. Full details are in [hci/README.md](hci/README.md).

## How it works

- **Where the AirPods are:** AirPods broadcast a Bluetooth LE "proximity pairing" advert (Apple type 0x07)
  with battery, charging, in-ear, lid and connection state. PodPC reads it to know whether they are in
  your ears, in the case, or busy on the iPhone (playing music or on a call).
- **Switching:** in basic mode the PC connects or disconnects the AirPods' audio (`KSPROPERTY_ONESHOT_RECONNECT`).
  With the proxy, the PC sends the same "smart routing" messages a Mac does, so the AirPods move their
  audio between hosts without dropping either link.
- **"Moved to Mac" on the iPhone:** the proxy rewrites the PC's Bluetooth Device ID to Apple's vendor ID
  on the AirPods link only. The AirPods then treat the PC as an Apple device and relay the hand-over to
  the iPhone. The iPhone shows the *type* of device it was given (Mac, iPad...), not a free-text name,
  so the banner says "Mac".
- **Is the PC playing?** Core Audio session meters, with system sounds ignored. Pause and resume use
  Windows' media controls, so they work with browsers, Spotify and Media Player.
- **The proxy:** a user-mode USB/IP server talks to the radio through WinUSB. Every HCI packet passes
  through it; on the AirPods link it opens L2CAP PSM 0x1001 (AAP). It holds Windows' traffic to the
  controller's buffer count so the radio is never overfilled.

Source map:
- [PodPC.cs](PodPC.cs): app, BLE, switching logic
- [Glass.cs](Glass.cs): popup
- [Audio.cs](Audio.cs): Core Audio and media controls
- [Aap.cs](Aap.cs), [AppAap.cs](AppAap.cs): AAP messages
- [hci/](hci): the proxy

## FAQ

### Can AirPods automatically switch between an iPhone and a Windows PC?
Not by themselves: Apple's automatic switching only covers devices signed in to the same Apple ID.
PodPC adds it on Windows. It watches what the PC is playing and whether you're wearing the AirPods,
and moves them over and back for you.

### Why do my AirPods keep connecting to my laptop instead of my iPhone?
Windows reconnects to paired audio devices whenever it can. PodPC hands the AirPods back to the
iPhone when the PC has been silent for a while (20 s after an automatic reconnect, 60 s after playback). With the
proxy they stay linked to both, and go to the iPhone as soon as it plays.
It never takes them while your iPhone is on a call.

### How do I see AirPods battery on Windows 11?
Install PodPC. The popup shows left, right and case battery whenever you open the case, take a bud
out, or click the tray icon.

### Can I change AirPods noise cancellation / Transparency mode on Windows?
Yes, with the AAP proxy installed: use the buttons on the card, press **Ctrl+Alt+N**, or run
`PodPC anc|transparency|adaptive|off`. Only the modes your AirPods accept are shown. AirPods Pro 2 and Pro 3 have no
"Off" unless you allow it on the iPhone (Settings › your AirPods › Off Listening Mode).

### What are the settings?
There are two, behind the gear on the card. PodPC works everything else out for itself.
- **Switch automatically:** play something on this PC and your AirPods come over.
- **Smart listening:** turns on Adaptive noise control, Personalized Volume and Conversation Awareness together, so
  the sound follows the noise around you and drops while you talk. These settings are kept in the AirPods, so your
  iPhone shows them too, and turning this off puts back what you had. It needs the proxy and AirPods that support it.

<p align="center"><img src="docs/images/popup-settings.png" width="420" alt="PodPC settings: Switch automatically and Smart listening"></p>

### Will my iPhone say "Moved to" my PC?
Yes, with the proxy. iOS shows a device type rather than the PC's name, so it reads "Moved to Mac".

### Does it need a driver, Test Mode or Secure Boot changes?
The basic app installs no drivers. The optional proxy uses two sets: WinUSB, which is built into Windows, and
[usbip-win2](https://github.com/vadimgrn/usbip-win2), an open-source project whose two kernel drivers are signed
by Microsoft. Because they're signed, you never need Test Mode, and Secure Boot stays on.

*Earlier versions of this page said "no kernel driver". That was wrong for the optional proxy.*

### How do I know the download is safe?
You don't have to take my word for it:
- **All the code is here**, and it's plain C# with no packages pulled in from elsewhere.
- **GitHub builds the download, not my laptop.** Each release from v0.10 on is compiled from this repository on
  GitHub's servers, and the [build log](../../actions) is public. The same run installs PodPC on a clean
  Windows machine, upgrades it from the old version and uninstalls it.
- **You can check that your file is the one GitHub built:**
  `gh attestation verify PodPCSetup.exe --repo jallkay/PodPC`. Its SHA-256 is in `SHA256SUMS.txt` too.
- It has no accounts, ads or telemetry. Problem reports are saved to your Desktop and go nowhere unless you
  send them.

**Why do some virus scanners flag it?** The app is new, unsigned, and does things scanners are wary of: it asks for
admin, adds a service and changes the Bluetooth driver (the last two only with the proxy). On 23 December 2026, 5 of the 68
scanners on VirusTotal flagged version 0.10, including Microsoft's. I believe those are false alarms, and 0.11 changes how the
installer is built to make them less likely. If your scanner blocks it, please [say which one](../../issues).

If you'd rather be careful, install only the basic app first: it runs without admin rights and changes nothing
in Windows.

### Windows audio breaks when my AirPods switch to hands-free. Does this help?
It's designed to avoid the switch that sets it off. Windows can use AirPods for good-quality stereo or for the
microphone, and changes between them when an app opens the mic. PodPC keeps the microphone side turned off, turns it
on when a call app is using the mic, and turns it off about 30 seconds after the call. During the call itself you
still get Windows' normal call quality.

With the basic app this on/off switching has been tested. **With the optional proxy, a short Zoom call has
worked, but long calls and other call apps haven't been tried.** If calls matter to you, start with the basic app, and please
[report](../../issues) how they go.

### Does it do Spatial Audio?
No. Apple renders Spatial Audio on the iPhone, iPad or Mac, not in the AirPods, so there's nothing for a PC to switch
on. *Windows Sonic for Headphones* (Settings › System › Sound › your AirPods) works with any headphones, but it has
no head tracking.

### Someone else's AirPods are nearby. Will it mix them up?
With the proxy, no: your AirPods give PodPC their identity key when they connect, and it follows only that pair. Without
it, PodPC tells pairs apart by battery level and distance, which is right most of the time.

### Is it safe? Can I undo it?
The basic app changes nothing in Windows. The proxy backs up the Bluetooth driver first, restores it on
every exit, and can be removed with one command. See [Install](#install).

### Which AirPods are supported?
Tested: AirPods Pro 3. Other AirPods models (AirPods Pro 2, AirPods 4) use the same broadcast and
protocol and should work, but are untested; please report your results.

**AirPods Max and AirPods Max 2** get their own card: one battery, "On head" / "Off head" / "In Smart
Case", and the headphones drawn in their colour, including the (PRODUCT)RED edition (silver with a red
Digital Crown and red cushions). Set `colour=` in settings, or pick it in the installer. Nobody has
published which bits of the AirPods Max broadcast mean "on your head", so PodPC can learn them:
**Teach PodPC**, on the settings page, takes a minute (on, off, into the Smart Case) and saves what it
finds. AirPods Max support hasn't been tried on real AirPods Max yet.

<p align="center">
  <img src="docs/images/popup-max-red.png" width="380" alt="PodPC popup for AirPods Max (PRODUCT)RED: silver headphones with a red Digital Crown, 90% battery, on head">
  <img src="docs/images/popup-max-midnight.png" width="380" alt="PodPC popup for AirPods Max in Midnight, light mode">
</p>

### Something isn't working. How do I report it?
Settings › **Report a problem**. Say what happened in a sentence, and PodPC saves a zip to your Desktop with
its logs, settings, connection timings and a short system summary. Bluetooth addresses, your Windows user
name and the PC name are replaced before anything is written. Attach it to a
[GitHub issue](../../issues), or send it to whoever set PodPC up for you. Set `report_dir=` to a shared
folder (OneDrive, for example) to have a copy land there too.

## Command line

```
PodPC connect | disconnect | toggle | status
PodPC anc | transparency | adaptive | off
```

The rarely needed ones live in `settings.txt` next to the exe (quit PodPC before you edit it):
- `release_after`: seconds of silence before handing the AirPods back.
- `ear_pause` and `ear_pause_mode=one|both`: pausing when a bud comes out.
- `hands_free=auto|on|off` and `call_apps`: the AirPods mic.
- `ignore=Spotify,chrome`: apps that never trigger a take.
- `tray_battery=0|1`: battery in the tray icon.
- `colour=red|midnight|starlight|blue|purple|orange|silver|spacegray|skyblue|green|pink`: AirPods Max colour.
- `form=overear|buds`: force the headphones or the earbuds card if a model isn't recognised.
- `worn_bit`, `smart_case_bit`: what Teach PodPC learned (leave empty for the defaults).
- `report_dir`: a folder that also gets a copy of every problem report.

The log is `podpc.log`, in the same folder.

## Known limitations

- Calls are only lightly tested with the proxy installed: a short Zoom call worked, but long calls and
  other call apps haven't been tried.
- During calls the AirPods sound like a phone call, as they do with Windows itself. Stereo sound while the
  microphone is on isn't there yet; [WPods](https://github.com/FPNDev/wpods) can do it.
- The iPhone banner says "Mac" (see the FAQ).
- One Bluetooth adapter at a time for the proxy, and only a whole USB device, not one function of a
  composite device.
- Some Bluetooth devices paired before the proxy was installed may need pairing again.
- The proxy uses one AirPods pair, picked when the service is installed.

## Uninstall

- **App:** tray › Quit, delete `PodPC` from `shell:startup`, and delete `%USERPROFILE%\.airpods-autoswitch`.
- **Proxy:** `PodPCProxy.exe --uninstall-service`, run elevated.
- **Mic tasks:** `Unregister-ScheduledTask -TaskPath '\PodPC\' -Confirm:$false`.

## Credits

The proxy's design and safety model are ported from
[Gumko/airpods-native-win](https://github.com/Gumko/airpods-native-win) (MIT). Protocol details come from
the reverse-engineering work of [LibrePods](https://github.com/librepods-org/librepods),
[AirPodsDesktop](https://github.com/SpriteOvO/AirPodsDesktop), [WPods](https://github.com/FPNDev/wpods),
[MagicPods](https://github.com/steam3d/MagicPods-Windows), [ToothTray](https://github.com/m2jean/ToothTray)
and [easy-handoff](https://github.com/tattsun/easy-handoff). See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

MIT licensed. AirPods, iPhone and Mac are trademarks of Apple Inc. This project is not affiliated with Apple.

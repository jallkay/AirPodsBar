# AirPodsHci: AirPods protocol proxy for the PC's own Bluetooth radio

`AirPodsHci.exe` lets AirPodsBar talk AAP (Apple's accessory protocol: noise-control modes, ear detection,
the "Moved to ..." handover between iPhone and PC, Device ID based two-host mode) to the AirPods through
the PC's **own** Bluetooth adapter. It needs no new driver, no test signing, no BIOS or Secure Boot change:

1. The physical USB Bluetooth radio (here: Intel 8087:0032) is moved from its vendor driver to Windows'
   **inbox, Microsoft-signed `winusb.inf`** (section `USB\MS_COMP_VMREDIR`).
2. The proxy opens it with WinUSB and exports it over USB/IP on `127.0.0.1:3240` (bus `1-1`).
3. **usbip-win2** (Microsoft-signed) attaches it back, so Windows' normal Bluetooth stack runs on a virtual copy
   of the same radio. Keyboard, mice, audio and everything else keep working, and every HCI packet passes through us.
4. On the AirPods link only, the proxy opens the AAP channel (L2CAP PSM 0x1001) and rewrites the SDP Device ID
   record to Apple (`SdpDid.cs`; no `BTHPORT DIDVendorID` registry change). All other traffic is untouched.

When it stops for any reason, the radio goes back to its original driver.

## Install

Prerequisite: `winget install --id vadimgrn.usbip-win2`

From an elevated prompt:

```
build-hci.cmd
AirPodsHci.exe --status                  (read-only: adapter, backup, AirPods, usbip, service, self-tests)
AirPodsHci.exe --install-service [--mac A1B2C3D4E5F6]
```

`--install-service` copies the exe to `%ProgramFiles%\AirPodsBar\` (a folder normal users can't write to,
because the service runs as SYSTEM), creates the service **AirPodsBarHci** and starts it. The service is set up as:
- delayed automatic start,
- failure actions restart (4 s), restart (12 s), then run `AirPodsHci.exe --restore-bluetooth`, reset after 10 min,
- a 60 s pre-shutdown window, so the radio is put back on its own driver **before** Windows shuts down or restarts,
- a trigger start when this adapter appears on WinUSB (only after an unclean stop, e.g. a power cut), so Bluetooth is
  repaired seconds after boot instead of after the delayed start.

If several AirPods are paired, the connected ones are used; pass `--mac` to pick.

To try it without the service: `AirPodsHci.exe --run-console --auto-takeover` (Ctrl+C restores Bluetooth).

## Uninstall

```
AirPodsHci.exe --uninstall-service
```

This stops the service (which restores Bluetooth), verifies the native driver, then deletes the service.
If Bluetooth can't be verified, the service is kept (set to manual start) and you're told what to do.
`%ProgramFiles%\AirPodsBar` and `%ProgramData%\AirPodsBar` (backup + log) are left; delete them if you like.

## Emergency restore (Bluetooth not working)

Use a wired or built-in keyboard and run in an **elevated** prompt:

```
"%ProgramFiles%\AirPodsBar\AirPodsHci.exe" --restore-bluetooth
```

- It stops the service first, if it is running.
- If it says another proxy is running, press Ctrl+C in that console, or end `AirPodsHci.exe` in Task Manager.
  `--force` skips that check; use it only for a hung process.
- With no backup file, it still repairs any physical Bluetooth radio left on WinUSB or with no driver.
- Exit code 3 means Windows needs a restart to finish. Restart and the original driver loads.

Last resort without the exe: Device Manager -> the adapter (under "Universal Serial Bus devices" while on WinUSB) ->
Uninstall device (do **not** tick "delete the driver") -> Action -> Scan for hardware changes. Or in an elevated prompt:
`pnputil /remove-device "<instance id from %ProgramData%\AirPodsBar\bt_driver_backup.txt>"` then `pnputil /scan-devices`.

## How safety works

- **Backup first.** `%ProgramData%\AirPodsBar\bt_driver_backup.txt` (`key=value` lines: instance ID, original service,
  INF, INF section, provider, version, strikes) is written durably (write-through plus an atomic rename) **before** any
  driver change. The folder is SYSTEM + Administrators full, Users read; a folder owned by anyone else, or a link, is refused.
- **Read-only preflight.** Nothing is changed until the adapter, AirPods, usbip-win2, `--receive-mode` support,
  TCP port 3240 and the `winusb.inf` `MS_COMP_VMREDIR` node have all been checked.
- **Takeover** (`DriverSwap.TakeOver`): disconnect AirPods audio cleanly (KS property `{7FA06C40-...}` id 1),
  record the strike, install the NULL driver, then install `winusb.inf` `USB\MS_COMP_VMREDIR` (DI_ENUMSINGLEINF +
  DI_FLAGSEX_ALLOWEXCLUDEDDRVS), then verify the device started on WINUSB. **Any** error or reboot request rolls back immediately.
- **Restore** (`DriverSwap.Restore`): detach only our USB/IP port, cancel usbip-win2's own retries, then try in order
  (1) the exact original INF, (2) Windows' best driver, (3) NULL driver + best driver, (4) `pnputil /remove-device` +
  `/scan-devices`. It succeeds only when the device is **started on the saved original service** (e.g. BTHUSB); an INF
  difference is reported. It never touches a device on a driver it didn't install.
- **Only the physical radio.** The real adapter is recognised by its device-tree ancestry (`ROOT\ACPI_HAL`). The usbip
  virtual copy has the same VID/PID and is never switched. Composite-function and multi-radio setups are refused.
- **3 strikes.** Every takeover records a strike and only a clean stop clears them. Three unclean exits in 10 minutes
  restore the native driver and refuse to take over again.
- **Supervisor.** Each USB/IP session is an epoch. After a healthy session (a Modern Standby / USB reset), it reconnects
  with no strike and up to about 6 s of re-enumeration grace. Three failed epochs in a row restore Bluetooth and stop.
- **usbip-win2 specifics.**
  - From 0.9.8.0 (or when the version can't be read), `attach` **always** uses `--receive-mode low-latency`. The default
    zero-copy receive mode of 0.9.8.x can bugcheck (PFN_LIST_CORRUPT, vadimgrn/usbip-win2#209). If usbip doesn't
    list the option, the proxy refuses to start. If it rejects it, the proxy stops and restores Bluetooth: it never
    falls back to the default mode.
  - `attach --once -r 127.0.0.1 -b 1-1`, bounded to 15 s.
  - After every detach, `usbip attach -r 127.0.0.1 -b 1-1 --stop` cancels usbip-win2's automatic reconnect attempts
    (they start about 30 s after a lost connection; `--once` only covers the first attach).
  - Detach targets only the `usbip port` record that matches both `usbip://127.0.0.1:3240/1-1` and the adapter's
    VID:PID. Ambiguous or invalid port numbers are refused.
  - usbip.exe is only run from `%ProgramFiles%\USBip` (never from PATH), and every utility call has a timeout.
- **Every exit restores:** Ctrl+C, closing the console, service stop, system shutdown (pre-shutdown), an unhandled
  exception (the handler detaches and restores before the process dies), a process kill (SCM restarts the service,
  which restores at start; the third crash runs `--restore-bluetooth`), and a power cut (restored at next boot by the
  trigger or delayed start).
- **One at a time.** The `Global\AirPodsBarHciProxy` guard stops a second proxy or restore from fighting a live one.

## Pipe protocol (`\\.\pipe\AirPodsBarHci`)

UTF-8, one message per line. Access is limited to SYSTEM, Administrators and interactive users; remote clients are
rejected; the server holds the first pipe instance so the name can't be squatted. Clients that fall behind
(1 MB / 2000 lines queued, or a 2 s write stall) are disconnected; the proxy never waits for a client.

Service to app:

- `status aap=0|1 handle=<n|-1> safe=0|1 rx=<n> tx=<n> scan=<-1|0|1> disc=<n|-1> err=<text or ->`
  This is sent on connect, on every change and as the reply to `ping`. `err=proxy not active` means no proxy is
  running; `err=proxy starting` means it is running but not attached yet.
- `aap <HEX>` is one AAP payload from the AirPods. New clients also get the last settings (`09` control) frames replayed.
- `ble <rssi> <HEX>`
- `acl-incoming` means the AirPods are connecting.
- `log <text>`

App to service:

- `send <HEX>` (at most 1024 bytes). Mic (`0x58`) and head-tracking (`0x17`) streams are refused.
- `safe 0|1`
- `ping`
- `quit-client`

The proxy does **not** claim the AirPods when the AAP channel opens (`ClaimOnOpen = false`). The app sends the claim
itself when the user switches, so a link-up never steals the AirPods from the iPhone.

## Files

`Contracts.cs` (shared interfaces), `DriverSwap.cs` (driver switch, backup, restore, usbip helpers),
`HciService.cs` (modes, supervisor, pipe server, service host, install), `WinUsbHost.cs`, `UsbIpServer.cs`,
`L2capMitm.cs`, `SdpDid.cs`. Build: `build-hci.cmd` (the C# 5 compiler that ships with Windows; output `AirPodsHci.exe`, x64).

## Credits

- Design, safety model and protocol logic ported from **Gumko/airpods-native-win** (MIT),
  `crates/airpods-hci-service` (watchdog.rs, main.rs, scm.rs, ipc_server.rs, usbip_server.rs, winusb_host.rs,
  l2cap_mitm.rs), `crates/airpods-transport/src/pnp.rs` and `scripts/` (service.ps1, EMERGENCY-RESTORE-BLUETOOTH.ps1).
- **usbip-win2** by Vadym Hrynchyshyn (vadimgrn), the signed USB/IP client this relies on.
- Microsoft's inbox `winusb.inf` / WinUSB.

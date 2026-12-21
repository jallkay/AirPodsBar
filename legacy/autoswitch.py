"""
autoswitch.py - Apple-style automatic switching of AirPods between an iPhone and this PC.

Rules (modelled on what a Mac does):
  TAKE    when the PC *starts* playing sound, your AirPods are nearby with a bud in your
          ear, and they're not already connected to the PC -> connect them to the PC.
          (The iPhone loses them, just like when a Mac grabs them.)
  YIELD   if the AirPods leave the PC while it's still playing (the iPhone took them back,
          or you tapped them on the iPhone), don't fight it. Wait for the next fresh
          playback start on the PC.
  RELEASE when the PC has been silent for --release-after seconds, disconnect them so
          they fall back to the iPhone. This is the "hand back" half.

Everything is user-mode: BLE adverts (bleak / WinRT) + btaudio.exe (Bluetooth A2DP KS
property). No driver, no Test Mode, no admin.

Usage:
  python autoswitch.py --mac A1B2C3D4E5F6            # run it
  python autoswitch.py --mac A1B2C3D4E5F6 --dry-run  # log decisions, don't act
"""
import argparse
import asyncio
import os
import sys
import time

from bleak import BleakScanner
from winrt.windows.devices.bluetooth import BluetoothDevice, BluetoothConnectionStatus

HERE = os.path.dirname(os.path.abspath(__file__))
BTAUDIO = os.path.join(HERE, "btaudio.exe")

# Processes whose audio shouldn't count as "I started playing something on the PC".
DEFAULT_IGNORE = {"audiodg", "ShellExperienceHost", "SystemSettings", "Teams", "ms-teams",
                  "Discord", "steamwebhelper"}


LOG_PATH = os.path.join(HERE, "autoswitch.log")


def log(msg):
    line = f"{time.strftime('%Y-%m-%d %H:%M:%S')} {msg}"
    if sys.stdout is not None:          # console run (python.exe)
        print(line, flush=True)
    else:                               # hidden run (pythonw.exe): no console, use a file
        try:
            if os.path.exists(LOG_PATH) and os.path.getsize(LOG_PATH) > 1_000_000:
                os.replace(LOG_PATH, LOG_PATH + ".old")
            with open(LOG_PATH, "a", encoding="utf-8") as f:
                f.write(line + "\n")
        except OSError:
            pass


_lock = None


def single_instance():
    """Exit quietly if another copy is already running (e.g. started twice at login)."""
    global _lock
    import msvcrt
    _lock = open(os.path.join(HERE, "autoswitch.lock"), "w")
    try:
        msvcrt.locking(_lock.fileno(), msvcrt.LK_NBLCK, 1)
    except OSError:
        sys.exit(0)


class Pods:
    """Latest proximity-pairing advert (Apple type 0x07) from the nearest matching AirPods."""

    def __init__(self, model, min_rssi):
        self.model, self.min_rssi = model, min_rssi
        self.seen_at = 0.0
        self.rssi = -999
        self.in_ear = 0
        self.addr = None

    def on_adv(self, dev, adv):
        d = adv.manufacturer_data.get(0x004C)
        if not d or len(d) < 11 or d[0] != 0x07:
            return
        model = d[3] | d[4] << 8          # little-endian on air: "27 20" -> 0x2027
        if model != self.model or adv.rssi < self.min_rssi:
            return
        now = time.time()
        # Several sets of AirPods can be around (the adverts use random addresses that we
        # can't tie to yours without the AirPods' identity key). Take the strongest signal;
        # a fresh advert from the same address always refreshes.
        if dev.address != self.addr and now - self.seen_at < 3 and adv.rssi < self.rssi:
            return
        status = d[5]
        self.addr, self.rssi, self.seen_at = dev.address, adv.rssi, now
        self.in_ear = ((status >> 1) & 1) + ((status >> 3) & 1)   # buds in ear: 0, 1 or 2

    def nearby_and_worn(self):
        return time.time() - self.seen_at < 10 and self.in_ear > 0


async def run(cmd):
    p = await asyncio.create_subprocess_exec(*cmd, stdout=asyncio.subprocess.PIPE,
                                             stderr=asyncio.subprocess.DEVNULL,
                                             creationflags=0x08000000)  # CREATE_NO_WINDOW
    out, _ = await p.communicate()
    return p.returncode, out.decode(errors="replace").strip()


async def pc_playing(ignore, threshold):
    _, out = await run([BTAUDIO, "sessions"])
    for line in out.splitlines():
        parts = line.split(" ", 2)
        if len(parts) == 3:
            peak, _pid, proc = float(parts[0]), parts[1], parts[2]
            if peak >= threshold and proc not in ignore:
                return proc
    return None


async def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--mac", required=True, help="classic BT address of the AirPods, e.g. A1B2C3D4E5F6")
    ap.add_argument("--model", default="2027", help="AirPods model id in hex (Pro 3 = 2027)")
    ap.add_argument("--min-rssi", type=int, default=-72, help="ignore adverts weaker than this (dBm)")
    ap.add_argument("--take-after", type=float, default=1.0, help="seconds of PC sound before taking")
    ap.add_argument("--release-after", type=float, default=60, help="seconds of PC silence before handing back (0 = never)")
    ap.add_argument("--threshold", type=float, default=0.001, help="peak level that counts as sound")
    ap.add_argument("--no-ear-check", action="store_true", help="take even if no bud reports in-ear")
    ap.add_argument("--ignore", default="", help="extra comma-separated process names to ignore")
    ap.add_argument("--dry-run", action="store_true")
    a = ap.parse_args()

    mac = a.mac.replace(":", "").replace("-", "").upper()
    ignore = DEFAULT_IGNORE | {x.strip() for x in a.ignore.split(",") if x.strip()}
    pods = Pods(int(a.model, 16), a.min_rssi)
    dev = await BluetoothDevice.from_bluetooth_address_async(int(mac, 16))
    if dev is None:
        sys.exit(f"{mac} isn't paired with this PC")
    log(f"watching {dev.name} ({mac}); release after {a.release_after}s silence"
        + ("  [DRY RUN]" if a.dry_run else ""))

    async def act(op):
        if a.dry_run:
            log(f"(dry run) would {op}")
            return True
        rc, out = await run([BTAUDIO, op, mac])
        log(f"{op}: {out}")
        return rc == 0

    sound_since = None      # when the current stretch of PC sound began
    last_sound = time.time()  # last moment the PC made sound
    yielded = False         # iPhone took them mid-playback; wait for a fresh start
    last_action = 0.0
    was_connected = dev.connection_status == BluetoothConnectionStatus.CONNECTED

    async with BleakScanner(pods.on_adv, scanning_mode="active"):
        while True:
            await asyncio.sleep(0.5)
            now = time.time()
            connected = dev.connection_status == BluetoothConnectionStatus.CONNECTED
            proc = await pc_playing(ignore, a.threshold)

            if proc:
                if sound_since is None:
                    sound_since = now
                    yielded = False if now - last_sound > 3 else yielded
                    log(f"PC sound started ({proc})")
                last_sound = now
            elif sound_since is not None and now - last_sound > 2:
                sound_since = None
                log("PC went quiet")

            if connected != was_connected:
                log("AirPods " + ("connected to PC" if connected else "left the PC"))
                if not connected and sound_since is not None and now - last_action > 5:
                    yielded = True
                    log("taken by another device while PC was playing; waiting for a fresh play")
                was_connected = connected

            busy = now - last_action < 8
            # ---- TAKE ----
            if (not connected and not busy and not yielded and sound_since is not None
                    and now - sound_since >= a.take_after
                    and (a.no_ear_check or pods.nearby_and_worn())):
                log(f"taking AirPods (rssi {pods.rssi}, {pods.in_ear} in ear)")
                last_action = now
                await act("connect")
            # ---- RELEASE ----
            elif (connected and not busy and a.release_after > 0 and sound_since is None
                    and now - last_sound >= a.release_after):
                log(f"PC silent {int(now - last_sound)}s, handing AirPods back")
                last_action = now
                await act("disconnect")


if __name__ == "__main__":
    single_instance()
    while True:     # keep going through Bluetooth being toggled off, sleep/resume, etc.
        try:
            asyncio.run(main())
        except KeyboardInterrupt:
            break
        except SystemExit:
            raise
        except Exception as e:
            log(f"error: {e!r}; restarting in 15s")
            time.sleep(15)

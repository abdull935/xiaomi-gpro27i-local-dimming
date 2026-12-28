# Xiaomi G Pro 27i — Linux CLI & Tray GUI (v1.3.2)

Zero-`pip` Python 3 Linux port of the Windows **Xiaomi G Pro 27i (`XMI27B2`)** and **Redmi G Pro 27 CN (`XMIB015`)** Mini LED Local Dimming controller.

Works across **AMD (`amdgpu`)**, **NVIDIA (`nvidia`/`nouveau`)**, and **Intel (`i915`/`xe`)** GPUs via standard Linux `/dev/i2c-*` ioctl (`I2C_RDWR`).

---

## Which Download Should I Pick?

| Release File | Best For | Dependencies |
|---|---|---|
| **`xiaomi-dimming-linux`** | Scripts, hotkeys, SteamOS, Wayland/headless | Python 3 standard library only (~28 KB) |
| **`xiaomi-dimming-linux-gui`** | Silent system-tray icon & menu (KDE, GNOME, Ubuntu, Mint, Arch, XFCE, Waybar) + CLI passthrough | Python 3 + distro-bundled GTK3/AppIndicator or Qt/Tkinter (~63 KB, zero `pip` packages) |

---

## Quick Start

### Option 1: Pure CLI (`xiaomi-dimming-linux`)

```bash
chmod +x xiaomi-dimming-linux
./xiaomi-dimming-linux probe     # Read-only EDID, VCP, panel ID & firmware gate check
./xiaomi-dimming-linux toggle    # Flip Off <-> High
```

Optional: copy to `~/.local/bin/xiaomi-dimming` so you can run `xiaomi-dimming toggle` from anywhere or bind it to a desktop shortcut.

### Option 2: Silent System-Tray GUI (`xiaomi-dimming-linux-gui`)

```bash
chmod +x xiaomi-dimming-linux-gui
./xiaomi-dimming-linux-gui &
```

Features:
- **Silent on boot** — lives in your system tray (shown as `Xiaomi Dimming` in System Monitor, ~20 MB PSS, 0% idle CPU, zero background polling timers).
- **Dynamic circular tray icons:** amber sunburst = ON, gray slashed circle = OFF, blue = busy, red = error.
- **Left-click & compact menu:** left-clicking toggles **Off ↔ High / Medium / Low** (400 ms debounced); right-clicking opens the native desktop menu with live status header (`OFF · HDMI-A-1 · Intel`), `Toggle (Off <-> High/Medium/Low)`, `High / Medium / Low / Off`, `Settings ▸` (`Toggle Target: High / Medium / Low`, `Enforce Chosen Mode` with separate SDR/HDR memory via event-driven Wayland HDR + D-Bus wake listeners at 0% idle CPU, `Start on Login` via `~/.config/autostart/xiaomi-dimming.desktop`, `Copy Diagnostics`, `How to Bind Global Hotkey...`), and clean `Exit` (waits for any in-flight DDC/CI operation to finish).
- **Auto-detects the best tray backend:** native `Gio` D-Bus `StatusNotifierItem` (zero GTK3 loaded at idle) → `AyatanaAppIndicator3` → `AppIndicator3` → `Gtk.StatusIcon` (X11/XFCE) → `PyQt6/PySide6/PyQt5 QSystemTrayIcon` → compact popup window fallback if no tray host is present (e.g. stock GNOME without the AppIndicator extension).
- **CLI passthrough:** `./xiaomi-dimming-linux-gui probe` / `status` / `toggle` / `high` / `medium` / `low` / `off` also work directly from the terminal.

---

## Global Hotkeys on Linux (Wayland & X11)

Linux desktop environments manage global shortcuts natively (no background key-logger required):
- **KDE Plasma:** *System Settings → Keyboard → Shortcuts → + Add New → Command or Script* → `/path/to/xiaomi-dimming-linux toggle`
- **GNOME:** *Settings → Keyboard → Keyboard Shortcuts → Custom Shortcuts → +* → `/path/to/xiaomi-dimming-linux toggle`
- **Hyprland:** `bind = CTRL ALT, F11, exec, /path/to/xiaomi-dimming-linux toggle`
- **XFCE:** *Settings → Keyboard → Application Shortcuts → Add*

---

## I2C Requirements & Permissions

- Kernel module `i2c-dev` loaded (`sudo modprobe i2c-dev`)
- Read/write access to your GPU's display `/dev/i2c-*` device (often granted automatically via `uaccess` ACLs on Fedora, or via the `i2c` group):

```bash
# Load i2c-dev now and at boot
sudo modprobe i2c-dev
echo i2c-dev | sudo tee /etc/modules-load.d/i2c-dev.conf

# Grant i2c group access (re-login required)
sudo groupadd -f i2c
sudo usermod -aG i2c "$USER"
echo 'KERNEL=="i2c-[0-9]*", GROUP="i2c", MODE="0660"' | sudo tee /etc/udev/rules.d/45-ddc-i2c.rules
sudo udevadm control --reload-rules && sudo udevadm trigger
```

---

## CLI Commands & Exit Codes

```bash
./xiaomi-dimming-linux probe           # Full read-only EDID, VCP, panel ID & firmware gate diagnostics
./xiaomi-dimming-linux probe --json    # Machine-readable JSON output
./xiaomi-dimming-linux status          # Read current hardware mode & SC2E registers (read-only)
./xiaomi-dimming-linux toggle          # Flip Off <-> High (or --target medium|low)
./xiaomi-dimming-linux high            # Switch to High
./xiaomi-dimming-linux medium          # Switch to Medium
./xiaomi-dimming-linux low             # Switch to Low
./xiaomi-dimming-linux off             # Switch to Off
```

Optional config file (`~/.config/xiaomi-dimming/config.txt`, shared by CLI and Tray GUI):
```ini
target=high
allow_unknown_firmware=false
enforce_mode=false
desired_mode_sdr=off
desired_mode_hdr=unknown
```

| Exit Code | Meaning |
|---|---|
| `0` | Success |
| `1` | Unexpected error |
| `2` | Invalid command or usage |
| `3` | Monitor not found (`XMI27B2` / `XMIB015`) |
| `4` | Firmware not verified (read-only mode) or blocked by `DdcCommandPolicy` |
| `5` | DDC/CI timeout or protocol error |
| `6` | Partial state (write failed and rollback could not confirm clean restoration) |

---

## Building Standalone Release Files from Source

```bash
python3 linux/build_linux.py --check-reproducible
```

Produces deterministic, executable single-file zipapps (sorted ZIP entries + fixed timestamps, reproducible SHA-256):
- `dist/xiaomi-dimming-linux`
- `dist/xiaomi-dimming-linux-gui`

## Running Automated Unit Tests (Headless CI-Safe)

Runs all **33 Linux unit tests** (protocol, safety gate, Wayland HDR/Enforce, and headless tray GUI):

```bash
PYTHONPATH=linux python3 -m unittest discover -s linux/tests -v
```

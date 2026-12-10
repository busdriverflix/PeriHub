# PeriHub

Lightweight Linux manager for my peripherals (Logitech PRO X 2, DualSense, ROCCAT Vulcan II, SteelSeries Aerox 5, EarFun Air Pro 4+).

- `src/PeriHub.Core` – background process: tray icon (StatusNotifier), battery notifications, update check, Unix-socket API
- `src/PeriHub.Gui` – Avalonia window that talks to the core
- `deploy/install.sh` – builds and installs to `~/.local/share/perihub` with autostart

Requires `headsetcontrol` for headset control and `fwupd` for the update check.

The EarFun Air Pro 4+ is controlled over Bluetooth RFCOMM with EarFun's GAIA protocol. The command numbers come from the
protocol documentation in the [Gadgetbridge](https://codeberg.org/Freeyourgadget/Gadgetbridge) project (EarFun support); no code was copied.

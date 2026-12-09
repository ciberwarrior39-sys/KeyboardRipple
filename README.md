# Keyboard Ripple

Tray app for the **MSI Cyborg 15 A13UCK** 4-zone RGB keyboard:

- **Glow:** soft rainbow colour cycle while idle.
- **Ripple:** every key press sends a coloured wave outward from that key's zone, like a droplet in water.
- Settings window with live sliders, on/off toggle, optional start with Windows.

## How it works

MSI's Mystic Light SDK and Windows Dynamic Lighting can't control this keyboard, so the app
talks to the lighting controller directly (USB HID `1462:1601`) with the feature reports
captured from MSI Center:

| Report (ID 2, 64 bytes) | Meaning |
|---|---|
| `02 01 <mask>` | select zone (`01`/`02`/`04`/`08` = zones 1–4) |
| `02 02 03 58 02 00 00 0F 00 00` + 3× `[pos, R, G, B]` | set colour (3 gradient stops at 0/50/100; same colour = steady) |
| `02 A0` | save (what Mystic Light's Apply sends; this app never sends it) |

Key presses are read with a low-level keyboard hook (read-only, no input is sent).

## Build / install

Requires the .NET 10 SDK on Windows.

```
dotnet publish -c Release -o "%LOCALAPPDATA%\KeyboardRipple"
start "" "%LOCALAPPDATA%\KeyboardRipple\KeyboardRipple.exe"
```

Settings are stored in `%APPDATA%\KeyboardRipple\settings.json`.
Other MSI laptops may use a different controller or zone layout: use at your own risk.

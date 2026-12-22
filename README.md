<p align="center">
  <img src="docs/images/banner.svg" alt="NetSwitch Tray: switch between Ethernet and Wi-Fi on Windows without unplugging the cable" width="100%">
</p>

<p align="center">
  <a href="https://github.com/backzso/netswitch-tray/releases/latest"><img alt="Latest release" src="https://img.shields.io/github/v/release/backzso/netswitch-tray?label=download&color=1f6feb"></a>
  <img alt="Windows 10 and 11" src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D4">
  <img alt="Single C# file, no dependencies" src="https://img.shields.io/badge/dependencies-none-2ea043">
  <a href="LICENSE"><img alt="MIT License" src="https://img.shields.io/badge/license-MIT-lightgrey"></a>
</p>

# NetSwitch Tray: switch Ethernet ⇄ Wi-Fi on Windows without unplugging the cable

**NetSwitch Tray** is a tiny Windows tray app that lets you **use Wi-Fi instead of Ethernet while the cable is still plugged in**. One click switches your internet connection, and the optional **auto failover (UPS mode)** moves you to your **phone's mobile hotspot** within ~9 seconds when your home internet drops, then back to the cable when it recovers.

Made for people whose cable modem or ISP keeps dropping: keep your phone hotspot connected as a backup and stop pulling the Ethernet cable out every time.

- ✅ One-click **Ethernet ⇄ Wi-Fi switch**, no unplugging, no disabling adapters
- ✅ **Automatic internet failover** to a mobile hotspot (and back)
- ✅ **Hotspot data counter**: today / this month
- ✅ Shows which adapter your traffic **really** goes through
- ✅ **Single C# file, no dependencies**, built with the compiler that ships with Windows

---

## Why Windows keeps using Ethernet

When both Ethernet and Wi-Fi are connected, Windows sends traffic through the connection with the lowest **interface metric**, and Ethernet almost always wins. That's true even when the router behind the cable has **no internet** because the modem dropped: the Ethernet link is still "connected", so Windows keeps using it.

NetSwitch Tray changes the interface metrics through the Windows IP Helper API (`iphlpapi.dll`):

| Mode | Ethernet metric | Wi-Fi metric | Result |
|---|---|---|---|
| Cable | 5 | 500 | Traffic over Ethernet |
| Wi-Fi | 500 | 5 | Traffic over Wi-Fi / hotspot |
| Exit | automatic | automatic | Windows defaults restored |

Both adapters stay connected the whole time. Nothing is disabled, so switching is instant.

<p align="center">
  <img src="docs/images/how-it-works.svg" alt="How NetSwitch Tray fails over from Ethernet to a phone hotspot when the cable modem drops" width="100%">
</p>

## Features

<p align="center">
  <img src="docs/images/tray-menu.svg" alt="NetSwitch Tray right-click menu and automatic failover notification" width="100%">
</p>

### One-click switch
- **Left-click** the tray icon to flip between cable and Wi-Fi.
- 🟢 `E` = cable · 🔵 `W` = Wi-Fi · 🔴 `!` = on cable, but the cable has no internet.

### Auto failover (UPS mode)
- Checks the internet **over the cable** every 3 seconds.
- Cable has no internet for ~9 s → switches to Wi-Fi and shows a notification.
- Cable healthy for 60 s → switches back to cable. The wait stops it from flapping while a modem reboots.
- It detects a dead **internet**, not just a dead link. The router is usually still up when the modem drops, so a link check alone would miss it.
- A manual switch turns auto failover off, so the app never fights your choice. Turn it back on from the menu.

### Hotspot data counter
- Counts the bytes through your Wi-Fi adapter: **today** and **this month**.
- Reads Windows' own adapter counters, so nothing is sent.
- Shown in the menu and the tooltip, with a **Reset data counter** item.

### Real route check
- The menu and tooltip show **"Traffic goes via: …"**, asking Windows' routing table which adapter would reach the internet right now.
- The taskbar network icon keeps showing Ethernet while the cable is plugged in, so it can't tell you this.

### Zero hotspot cost for checks
The failover check is a TCP handshake to `1.1.1.1:443` / `8.8.8.8:443` sent **from the Ethernet adapter's own IP**. Nothing goes through Wi-Fi, so your mobile data is never used for checks.

## Download & install

1. Download `NetSwitchTray.exe` from the [**latest release**](https://github.com/backzso/netswitch-tray/releases/latest) (a SHA-256 checksum is attached), or build it yourself (below).
2. Connect your PC to your **phone hotspot** over Wi-Fi and keep the cable plugged in. Tip: set the hotspot's Wi-Fi profile to *Connect automatically*.
3. Run `NetSwitchTray.exe` and accept the admin prompt. Changing interface metrics needs admin rights.
4. Right-click the icon and enable **Start with Windows**. This creates an elevated Task Scheduler logon task, so there's no UAC prompt at every boot.

## Build from source

No Visual Studio and no .NET SDK. Windows already includes the C# compiler.

```bat
git clone https://github.com/backzso/netswitch-tray.git
cd netswitch-tray
build.bat
```

`build.bat` uses `%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe` and produces `NetSwitchTray.exe` next to it. The whole app is one readable file, [`NetSwitchTray.cs`](NetSwitchTray.cs).

## Verify it yourself

```powershell
# Which adapter does traffic to the internet use right now?
Find-NetRoute -RemoteIPAddress 1.1.1.1 | Select-Object -First 1 InterfaceAlias

# Current interface metrics (lower wins)
Get-NetIPInterface -AddressFamily IPv4 | Sort-Object InterfaceMetric |
  Format-Table InterfaceAlias, InterfaceMetric, ConnectionState
```

## What it touches

| Where | What |
|---|---|
| Network adapters | Interface metric of your physical Ethernet and Wi-Fi adapters (restored on **Exit**) |
| `%APPDATA%\NetSwitchTray\` | `route.txt`, `auto.txt`, `usage.txt` (your last choice, auto mode, data counter) |
| Task Scheduler | `NetSwitchTray` logon task, only if you enable *Start with Windows* |

Virtual adapters (Hyper-V, WSL, VMware, VirtualBox, VPN, WireGuard, TAP…) are ignored.

## FAQ

**How do I make Windows use Wi-Fi instead of Ethernet without unplugging the cable?**
Give Wi-Fi a lower interface metric than Ethernet. NetSwitch Tray does exactly that with one click, and puts it back when you exit.

**Can Windows automatically fail over from Ethernet to Wi-Fi or a mobile hotspot?**
Not when the Ethernet link stays up but the internet behind it is gone, which is the usual case when a cable/DSL modem drops. NetSwitch Tray's auto failover checks real internet reachability over the cable and switches for you.

**Will my downloads, games or calls survive a switch?**
Open TCP connections drop once and reconnect, because the traffic now leaves from a different IP. No app can avoid that. Most apps reconnect within seconds.

**Does it use my mobile data when I'm on the cable?**
Not for checks. All checks go over the cable. Windows itself may send a tiny amount of background traffic over a connected Wi-Fi network, and the data counter shows it.

**Does it work on Windows 10?**
Yes, on Windows 10 and Windows 11 (x64). It needs .NET Framework 4.x, which is built into both.

## License

[MIT](LICENSE)

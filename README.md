# Zapret Launcher

[Русский](README.ru.md) · **English**

**Discord, YouTube and Telegram working again — with one click.** Zapret Launcher is a friendly Windows app for [zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) by Flowseal, with a built-in VPN client. No more `.bat` files, console windows or trying strategies by hand: the launcher finds one that works, keeps it up to date and fixes things when they break.

<p align="center">
  <img src="docs/screenshots/demo-en.gif" alt="Zapret Launcher: bypass, VPN, domains and settings" width="820">
</p>

<table>
  <tr>
    <td width="50%"><img src="docs/screenshots/vpn-en.png" alt="Built-in VPN"></td>
    <td width="50%"><img src="docs/screenshots/main-light-en.png" alt="Light theme"></td>
  </tr>
  <tr>
    <td align="center">Built-in VPN: flags, ping, subscription</td>
    <td align="center">Light theme</td>
  </tr>
  <tr>
    <td width="50%"><img src="docs/screenshots/settings-en.png" alt="Settings"></td>
    <td width="50%" align="center"><img src="docs/screenshots/flyout-en.png" alt="Tray mini window" width="330"></td>
  </tr>
  <tr>
    <td align="center">Settings in tabs</td>
    <td align="center">Mini window by the tray — click the tray icon</td>
  </tr>
</table>

## Install in a minute

1. Download **ZapretLauncherSetup.exe** from [Releases](https://github.com/Pont1fe/zapret-launcher/releases/latest).
2. Run it and click “Install”. The launcher goes to `C:\ZapretLauncher` and downloads the latest zapret on first start.
3. Click the big on/off card — or “Find best strategy” and let the launcher find the one that works with your ISP.

Or with [Scoop](https://scoop.sh) — it downloads the same installer and runs it:

```
scoop bucket add zapret-launcher https://github.com/Pont1fe/zapret-launcher
scoop install zapret-launcher
```

> Windows SmartScreen may warn that the app is unsigned: “More info” → “Run anyway”. Antivirus software may flag the WinDivert driver that zapret needs — add the launcher folder to exclusions.

## What it does

The robot on Home shows connection status. Click it to check sites or find out why traffic is paused. Use the controls beside it to change the accent color or pause motion. The Network graph includes VPN traffic. The VPN graph uses the tunnel’s own counters.

### 🛡️ Bypass without the hassle
- **One button** and bypass is on. winws runs without a console window, the launcher lives in the tray.
- **Automatic strategy search**: tests every strategy against Discord, YouTube, YouTube video and Telegram and turns on the best one, with live progress on the card.
- **Watchdog**: restarts a crashed winws and picks a new strategy by itself when sites stop opening.
- **Per-network strategies**: home, mobile hotspot and the café Wi-Fi each remember what worked there.
- **Site cards** show whether Discord, YouTube and Telegram open and how fast; the “Last 24 hours” bar shows how bypass did all day.

### 🌍 Built-in VPN (new in 4.0)
- Paste a **vless / vmess / trojan / ss / hysteria2 / tuic** key, a subscription URL — or just **scan a QR code** from an image or straight from the screen.
- **Smart routing**: only the sites and apps you choose go through the VPN, or everything except Russian sites (“Russia direct” mode).
- **Server checks** open a page through each server. Filter the list, hide unresponsive servers and choose by response time or measured download speed. Automatic failover can switch to another server.
- **App routes** on Home show rules and explain why traffic is paused. Preview how pending VPN rules would affect a domain without contacting the site.
- **Never bypass the VPN** uses the full paths of the selected executables. Check the paths after updating an app. You can also require the expected public IP in the app profile. Explicitly switching VPN off or quitting the launcher removes protection.
- **Server history** is available from the pencil icon. Give a server a custom name and compare its successful checks, latency and speed over 7 and 30 days.
- Servers grouped by country with flags, subscription traffic and expiry, a speed graph and a live list of connections.
- Keys with the **xhttp** transport work through the Xray core, downloaded automatically.
- **AmneziaWG** servers, Amnezia Premium included: add the file from the Amnezia app (“Configuration files”) with the “AmneziaWG file…” button; the AmneziaWG core downloads itself.

### 💬 Telegram
- Desktop through the local [tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy), Web through hosts entries — one switch.

### ✨ Nice touches
- **Auto-update** of zapret, tg-ws-proxy and the launcher itself. Don't like a new version? Roll back with one click.
- **Ready-made site sets** — YouTube, Discord, Instagram, ChatGPT and more with one click, for zapret and VPN routes. The sets update themselves: when a service adds a new domain, everyone gets it without a new release.
- **Secure DNS** (DNS over HTTPS), **Game Filter**, **IPSet** and your own domains right in the window, no `service.bat` needed.
- **Settings backup** to a file and back — handy when reinstalling Windows.
- **Save report** and **Report a problem**: logs and system info in one archive (without VPN keys or server addresses); “Report a problem” also opens a new GitHub issue with the versions filled in.
- Dark and light themes, accent color, interface scale, Mica background.
- Windows notifications with action buttons, start with Windows without a UAC prompt, taskbar icon menu.
- Russian and English interface; uninstall from Windows “Installed apps”.

## Build from source

The [development journal](docs/DEVELOPMENT.md) covers the Windows build, feature acceptance criteria, known issues and test results in Russian.

Only Windows 10/11 is required — the C# compiler of .NET Framework 4.8 that ships with Windows is used:

```
powershell -ExecutionPolicy Bypass -File build.ps1
```

`ZapretLauncher.exe` and `ZapretLauncherSetup.exe` appear in `dist`. Logic tests (VPN key parsing, domains, sets, hosts, translation) run after the build; they don't open the window or touch the bypass and VPN:

```
powershell -ExecutionPolicy Bypass -File tests\run.ps1
```

UI tests open a copy of the window in demo mode (no bypass, VPN or updates) and click through it: page navigation, the drag area of the top bar, 130% scale:

```
powershell -STA -ExecutionPolicy Bypass -File tests\ui.ps1
```

Releases are built by GitHub Actions: bump `AppVersion` in `app/App.cs`, update `RELEASE_NOTES.md` and push a tag `vX.Y.Z`. If the tests fail, the release is not published.

- `app/` — the launcher (WPF): `Launcher.cs` main window, the rest in `Launcher.*.cs` by area (`Bypass`, `Watchdog`, `Vpn`, `VpnRoutes`, `Lists`, `Network`, `Updates`, `Pages` and others), `Watchdog.cs` when the watchdog waits, restarts and picks a strategy, `Zapret.cs` zapret handling, `Vpn.cs` VPN (sing-box and Xray), `AmneziaWG.cs` AmneziaWG servers, `Telegram.cs`, `Network.cs` site and network checks, `Toast.cs` notifications, `I18n.cs` translation, `Shell.cs` icons, shortcuts, self-update, `ui.xaml` layout.
- `installer/` — the installer (WinForms).
- `presets/sites.json` — the ready-made site sets the launcher downloads ([how to edit](presets/README.md)).
- `tests/` — logic tests.

## Credits

- [Flowseal/zapret-discord-youtube](https://github.com/Flowseal/zapret-discord-youtube) and [bol-van/zapret](https://github.com/bol-van/zapret) — the bypass itself.
- [Flowseal/tg-ws-proxy](https://github.com/Flowseal/tg-ws-proxy) — the Telegram Desktop proxy.
- [SagerNet/sing-box](https://github.com/SagerNet/sing-box), [XTLS/Xray-core](https://github.com/XTLS/Xray-core) and [AmneziaWG](https://github.com/amnezia-vpn/amneziawg-windows-client) — the VPN cores.
- [ZXing.Net](https://github.com/micjahn/ZXing.Net) — QR code reading, [flagcdn.com](https://flagcdn.com) — country flags.

This is an unofficial wrapper; zapret, tg-ws-proxy, sing-box, Xray and AmneziaWG are downloaded directly from their authors' releases.

## License

[MIT](LICENSE). The programs the launcher downloads (zapret, tg-ws-proxy, sing-box, Xray, AmneziaWG) keep their own licenses. The launcher includes [ZXing.Net](https://github.com/micjahn/ZXing.Net) under the [Apache License 2.0](https://github.com/micjahn/ZXing.Net/blob/master/COPYING).

# AI Studio Proxy v0.1.0

First public release — a local, OpenAI-compatible API for Gemini models, powered by your own
Google account. No API key to buy, no Google Cloud project, no Python runtime.

## Downloads

| File | Platform | Size |
|---|---|---|
| `AiStudioProxy.exe` | Windows 10 (1809+) / 11, x64 | ~55 MB |
| `aistudioproxy_0.1.0_amd64.deb` | Ubuntu 18.04 / 20.04 / 22.04 / 24.04+ and any Debian-based distro with glibc 2.17+, x64 | ~48 MB |
| `AiStudioProxy` (raw binary) | Linux x64, portable — run it directly if you prefer no install | ~55 MB |

**Windows:** download the exe and double-click. That is the whole install.

**Ubuntu/Debian:** install with

```bash
sudo apt install ./aistudioproxy_0.1.0_amd64.deb
```

The package registers a launcher (`/usr/bin/aistudioproxy`), a desktop menu entry and a hicolor
icon set. One `.deb` covers every supported release: it depends only on glibc 2.17+, the X11
stack, fontconfig, and either OpenSSL 1.1 or 3.x.

## Highlights

- **OpenAI-compatible endpoint** — point any client at `http://127.0.0.1:5050/v1` with the token
  from the app footer; streaming, tool calling and reasoning-token reporting included.
- **Multiple Google accounts** with three rotation strategies: `RoundRobin`,
  `HighestRemainingQuota`, `SequentialFailover`, plus automatic cooldown on quota exhaustion.
- **Live desktop app** — accounts page with quota bars, filterable request log (2,000-entry ring
  buffer), full settings, tray icon, light and dark themes.
- **Self-contained** — the .NET 8 runtime, Skia and HarfBuzz ship inside the single file.
  Nothing to install besides the app itself.
- **Encrypted local secrets** — DPAPI on Windows, AES-GCM on Linux. Tokens never leave the
  machine except to Google.

## Linux notes

- GPU rendering is used when `libegl1`/`libgl1` are present; otherwise the app falls back to
  software rendering automatically.
- Works on GNOME, KDE, XFCE and any X11 desktop with a tray; Wayland sessions run through
  XWayland.
- User state (accounts, tokens, settings) lives in `~/.local/share/AiStudioProxy` and survives
  upgrades — installing a newer `.deb` over this one keeps everything.

## Upgrade / uninstall

```bash
# upgrade: install the newer .deb over the old one
sudo apt install --reinstall ./aistudioproxy_0.1.0_amd64.deb

# uninstall (keeps your user data in ~/.local/share/AiStudioProxy)
sudo apt remove aistudioproxy
```

## Checksums (SHA-256)

```
a46ff47c088245938cccfea021e9bb08fb553fabb22453b70adc4c314206f6a6  AiStudioProxy.exe
e28e5b0b75b137263f466717dca11d6710d637bc09fa47e30ef17c6291b5d156  AiStudioProxy
305186010eab0a58ddce2e22f836fbed20071eb56f5329381653483df2c29970  aistudioproxy_0.1.0_amd64.deb
```

---

**Built with .NET 8 and Avalonia.** MIT licensed. Not affiliated with or endorsed by Google —
see the README disclaimer before use.

[YouTube](https://www.youtube.com/@TSCSAM) · [Instagram](https://www.instagram.com/tscsam.dev) ·
[Telegram](https://t.me/tscsam) · [GitHub](https://github.com/TSCSAM-DEV) · [DigitKey](https://digitkey.online)

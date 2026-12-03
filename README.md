<div align="center">

# AI Studio Proxy

**A local, OpenAI-compatible API for Gemini models — powered by your own Google account.**

No API key to buy. No Google Cloud project. No Python runtime. One executable.

[![Release](https://img.shields.io/github/v/release/TSCSAM-DEV/AiStudioProxy?style=flat-square)](https://github.com/TSCSAM-DEV/AiStudioProxy/releases)
[![License](https://img.shields.io/github/license/TSCSAM-DEV/AiStudioProxy?style=flat-square)](LICENSE)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20%7C%20Linux%20x64-0078D6?style=flat-square)](https://github.com/TSCSAM-DEV/AiStudioProxy/releases)
[![.NET](https://img.shields.io/badge/.NET-8.0-512BD4?style=flat-square)](https://dotnet.microsoft.com/)
[![Avalonia](https://img.shields.io/badge/Avalonia-11.2-8B44AC?style=flat-square)](https://avaloniaui.net/)

[Download](https://github.com/TSCSAM-DEV/AiStudioProxy/releases) · [Features](#features) · [Quick start](#quick-start) · [API](#api) · [Build](#build-from-source) · [<img width="16" height="12" alt="flag" src="https://img.shields.io/badge/%D9%81%D8%A7%D8%B1%D8%B3%DB%8C-grey?style=flat-square"> README فارسی](README.fa.md)

</div>

![AI Studio Proxy](docs/screenshot.png)

---

## What it is

AI Studio Proxy runs a small HTTP server on your machine that speaks the OpenAI
`/v1/chat/completions` protocol and forwards every request to Gemini. It authenticates with a
Google account you already have — the same identity the Android Studio plugin uses — instead of
a purchased API key.

Anything that accepts a custom OpenAI base URL can then talk to Gemini: coding agents, chat
front-ends, SDKs, scripts, browser extensions.

Point your client at:

```
http://127.0.0.1:5050/v1
```

and use the token shown in the app footer as the API key. That is the whole setup.

### Why not just use the official API?

| | Official Gemini API | AI Studio Proxy |
|---|---|---|
| Credential | API key from AI Studio | Your Google account sign-in |
| Billing | Pay per token | Uses your existing account quota |
| Interface | Google native | OpenAI-compatible |
| Token rotation | Single key | Multiple accounts, automatic failover |
| Data path | Google API endpoint | Same Google backend, local hop |

---

## Features

### Protocol and compatibility

- **OpenAI-compatible** `/v1/chat/completions`, streaming and non-streaming, plus `/v1/models`.
- **Server-sent events** with a 15-second keepalive comment, so long generations survive proxies
  and clients that would otherwise time out.
- **Tool calling** with `thoughtSignature` preservation — the signature cache (24 h TTL,
  4096 entries, persisted to disk) is replayed on the next turn, which is what makes multi-step
  function calling actually work against this backend. Calls without upstream ids get a
  deterministic id derived from the call payload, so their signatures survive restarts too.
- **Reasoning tokens** surfaced as `usage.completion_tokens_details.reasoning_tokens`, and
  thinking text streamed as DeepSeek-style `reasoning_content` deltas (OpenAI clients ignore
  the extra field; agent clients render it).
- **Thinking budget control (v0.2.3)** — the Android Studio experiences default to `HIGH`, which
  spends 100–250 thinking tokens even on a one-word answer, and an agent client replays the whole
  history at every step, so that cost is paid again on every turn. The proxy now defaults to
  `LOW` (set `ThinkingLevel` to override, `""` to leave the model default alone), and honours a
  per-request `reasoning_effort` field when a client wants more or less.
- **Legacy model aliases** so older client configurations keep working unchanged.

### Multimodal (v0.2.0)

- **Images** via base64 data URLs of any MIME type (`image/png`, `image/webp`, `image/gif`, …).
- **Remote http(s) image URLs** are downloaded and inlined automatically (20 MB practical cap,
  30 s timeout, follows the configured upstream proxy). Disable with `FetchRemoteMedia: false`.
- **Audio** via OpenAI `input_audio` parts (`wav`, `mp3`, `ogg`, …) → inline audio blobs.
- **Files/documents** via `file`/`input_file` parts with base64 `file_data` — PDF, text, CSV,
  JSON, video containers (mp4/webm), anything the backend accepts. `file_id` is rejected with a
  clear 400 (there is no Files API behind this proxy); http(s) file URLs are fetched instead.
- **Unknown part types are rejected with a 400** naming the type — nothing is silently dropped.

### Tools and MCP (v0.2.0)

- **Raw JSON Schema passthrough**: tool parameter schemas go upstream verbatim through the
  `parameters_json_schema` field, so `$defs`, `$ref`, `oneOf`/`anyOf`, recursive structures and
  MCP-scale tool lists arrive exactly as the client wrote them — no inlining blow-up, which is
  a large token saving on every turn. Set `RawToolSchemas: false` for the legacy cleaned-schema
  path.
- **Tool names sanitized**: names outside Google's charset (spaces, `!`, unicode — common in
  MCP server tools) are mapped to safe forms and restored on the way back, so tool calls return
  with the client's original names.
- `tool_choice` omitted → no `toolConfig` sent (the proto default already means AUTO).

### Accounts and quota

- **Multiple Google accounts** in one pool, each signed in once.
- **Three rotation strategies**:
  - `RoundRobin` — spreads load evenly, one advance per request.
  - `HighestRemainingQuota` — prefers the account with the most headroom, ranked from real quota reads.
  - `SequentialFailover` — keeps one account serving until its quota is spent, then moves to the next in list order.
- **Two-way exhaustion detection**: a quota read at or near zero parks the account until Google's
  reported reset time, and a `RESOURCE_EXHAUSTED` reply parks it for the cooldown. Both are
  clamped to 60–3600 seconds so a bogus timestamp cannot park an account for days.
- **At most 4 accounts tried** per generation before returning a real error.
- **Live quota bars** per account, per model, with percentage and reset time.

### Reliability details that matter

- **A failed tool call is an error, not a "success" (v0.2.3).** When Google ends a turn with
  `MALFORMED_FUNCTION_CALL` or `UNEXPECTED_TOOL_CALL` there is no text and no call in the
  response; mapping that to `stop` told an agent "the model finished normally", so it reported
  success while nothing had run. Both reasons now surface as a `502 malformed_tool_call`.
- **Every rotation trigger actually rotates (v0.2.3).** The status table used to be keyed by
  `"PERMISSION_DENIED"`-style names while the lookup built `"PERMISSIONDENIED"` from the enum, so
  10 of 16 failure codes became a `502` and rotation never fired. Mapping is now a switch on the
  enum itself, so a `403 Verify your account` or a `429` rotates to the next account.
- **Parallel tool calls survive the echo (v0.2.3).** Google signs only the first `functionCall`
  of a turn; the replay now stamps that signature onto every sibling, which is what fixes
  `INVALID_ARGUMENT ... missing a thought_signature ... position 2`.
- **Tool-name sanitization is symmetric (v0.2.3).** Declarations, echoed calls and
  `functionResponse` parts all use the same safe spelling, so a `default_api:write_file` tool
  works end to end. The reverse map is a `ConcurrentDictionary`, so parallel requests cannot
  corrupt it.
- A `403` from Google's frontend (before the gRPC layer answers) is decoded from the error text
  and treated as a real rotation trigger. Mapped naively it would become a `502`, and the client
  would re-send the whole prompt — appending a second copy of the answer.
- Streaming never returns `200` with only an error frame: account availability is checked before
  the SSE headers go out.
- Account rotation during a stream only happens *before* the first content chunk. Usage-only and
  finish-only frames do not count as content, so a broken account is abandoned even if it sent
  metadata first. After real bytes are sent, a failure terminates the stream instead of replaying
  a partial answer.
- **A conversation ending on a model turn gets a minimal user nudge** instead of failing with
  `Requests ending with a model turn are not supported` — that is what a client retrying after
  an aborted generation sends. A trailing turn with unanswered tool calls is left alone.
- The signature cache is guarded by a lock; a proxy serving parallel requests both reads and
  writes it on every call.
- Fixed-time token comparison on every authenticated endpoint.

### Desktop app

- Native shell with light and dark themes, system theme following.
- **Accounts** page: one card per account with live status pill, enable toggle, quota bars.
- **Live Logs** page: every proxied request with model, account, status, latency; 2,000-entry ring buffer, filterable.
- **Settings** page: endpoint, routing, appearance, advanced, storage — with restart-on-change for host and port.
- **About** page: version, purpose, creator links.
- Tray icon with open / start-stop / copy endpoint / copy token / exit.
- Single-instance guard: a second launch focuses the running window instead of fighting for the port.
- Autostart with the user session: registry `Run` key on Windows, XDG autostart entry on Linux.
- **The proxy always dies with the app.** Every exit path releases the listening socket.

---

## Requirements

**To run — Windows**

- Windows 10 version 1809 (build 17763) or newer, or Windows 11 — **x64**
- Nothing else. The executable carries the .NET runtime, Skia, and HarfBuzz inside it.

**To run — Linux**

- Ubuntu 18.04 LTS or newer (any distro with glibc 2.17+ works) — **x64**
- The `.deb` package pulls the small X11/font stack it needs (`libfontconfig1`, `libx11-6`,
  `libxkbcommon`, …) automatically; OpenSSL 1.1 and 3.x are both accepted.
- Rendering uses the GPU when `libegl1`/`libgl1` are present and falls back to software otherwise.
- Works on GNOME, KDE, XFCE and any X11 desktop with a system tray. Wayland sessions run it
  through XWayland.

**To build**

- .NET 8 SDK (8.0.4xx or newer)
- Any OS — the project targets `net8.0` and publishes for `win-x64` and `linux-x64`.

---

## Quick start

### 1. Run it

**Windows** — download `AiStudioProxy.exe` from
[Releases](https://github.com/TSCSAM-DEV/AiStudioProxy/releases) and run it. There is no installer
and no extraction step — one file, double-click.

**Ubuntu / Debian** — download `aistudioproxy_0.2.3_amd64.deb` and install it:

```bash
sudo apt install ./aistudioproxy_0.2.3_amd64.deb
```

This puts the app in `/opt/aistudioproxy`, a launcher in `/usr/bin/aistudioproxy`, and a menu
entry under **AI Studio Proxy**. To upgrade, install the newer `.deb` over the old one — settings
and accounts are kept.

On first launch the app creates its state directory and prints the endpoint and token in the
footer.

### 2. Add a Google account

Click **Add account**. A browser window opens on Google's consent page. Approve once. The app
catches the loopback redirect, stores the refresh token locally, and the account appears as a card.

### 3. Start the proxy

Click **Start proxy**. The status pill turns green and the endpoint becomes live.

### 4. Point your client at it

```bash
curl http://127.0.0.1:5050/v1/chat/completions \
  -H "Content-Type: application/json" \
  -H "Authorization: Bearer sk-aistudio-..." \
  -d '{
    "model": "gemini-3.6-flash",
    "messages": [
      {"role": "system", "content": "You are a concise assistant."},
      {"role": "user", "content": "Explain what a proxy is in one sentence."}
    ],
    "stream": true
  }'
```

Or with any OpenAI SDK:

```python
from openai import OpenAI

client = OpenAI(
    base_url="http://127.0.0.1:5050/v1",
    api_key="sk-aistudio-...",
)
```

```javascript
import OpenAI from "openai";

const client = new OpenAI({
  baseURL: "http://127.0.0.1:5050/v1",
  apiKey: "sk-aistudio-...",
});
```

---

## Where state lives

Everything writable lives under your user profile, never beside the executable — a single-file app
must not write next to itself, because the extraction directory is temporary and the install
directory is often read-only.

**Windows**

```
%LOCALAPPDATA%\AiStudioProxy\
    appsettings.json        settings, written on first run so you can edit it by hand
    proxy-token             sk-aistudio-<48 hex>; the client credential
    accounts.json           account registry (id, email, credential path, timestamps)
    accounts\<id>.json      per-account OAuth credentials (access, refresh, expiry, scopes)
```

**Linux**

```
~/.local/share/AiStudioProxy/
    appsettings.json        settings, written on first run so you can edit it by hand
    proxy-token             sk-aistudio-<48 hex>; the client credential
    accounts.json           account registry (id, email, credential path, timestamps)
    accounts/<id>.json      per-account OAuth credentials (access, refresh, expiry, scopes)
```

Delete that folder and the app returns to a clean first-run state. Nothing is written anywhere
else, and nothing is sent anywhere except to Google.

> Your tokens are encrypted with DPAPI on Windows (scoped to your user account) and AES-GCM on
> Linux. They are not uploaded, synced, or shared.

---

## Configuration

`appsettings.json`, editable by hand:

```json
{
  "Host": "127.0.0.1",
  "Port": 5050,
  "Backend": "androidstudio",
  "Model": "gemini-3.6-flash",
  "AccountCooldownSeconds": 60,
  "TimeoutSeconds": 300,
  "ConnectTimeoutSeconds": 15,
  "LegacyAliases": true,
  "MinimizeToTray": true,
  "StartWithWindows": false,
  "StartOnLaunch": true,
  "Theme": "System",
  "RotationStrategy": "RoundRobin",
  "ThinkingLevel": "LOW",
  "IncludeThoughts": false,
  "UpstreamProxy": null
}
```

| Field | Meaning |
|---|---|
| `Host` | Bind address. `127.0.0.1` keeps it local; use `0.0.0.0` only on a trusted network. |
| `Port` | Listen port. Change it in Settings if something else owns 5050. |
| `Model` | Default model when a request omits one. |
| `AccountCooldownSeconds` | How long an account is parked after exhaustion. Clamped to 60–3600. |
| `TimeoutSeconds` | Upper bound for a single upstream generation. Clamped to 30–1800. |
| `ConnectTimeoutSeconds` | Connection timeout for the gRPC channel. Clamped to 5–120. |
| `LegacyAliases` | Honour older model names. Read per request, so no restart needed. |
| `RotationStrategy` | `RoundRobin`, `HighestRemainingQuota`, or `SequentialFailover`. |
| `ThinkingLevel` | `MINIMAL`, `LOW`, `MEDIUM`, `HIGH`, or `""` for the model default. Ships as `LOW`. A per-request `reasoning_effort` overrides it. |
| `IncludeThoughts` | Stream the model's thinking text as `reasoning_content` deltas. Thinking tokens are billed either way, so this changes display only. |
| `UpstreamProxy` | Optional HTTP/HTTPS proxy for the outbound gRPC connection. |

Out-of-range values are clamped on load, and a corrupt settings file falls back to defaults
instead of blocking startup. The app never refuses to boot because of a bad config.

---

## API

Base URL is `http://<host>:<port>/v1`. Every endpoint except `/health` requires the proxy token,
either as `x-api-key: <token>` or `Authorization: Bearer <token>`.

| Method | Path | Purpose |
|---|---|---|
| `GET` | `/health` | liveness probe, unauthenticated |
| `GET` | `/v1/models` | served model list |
| `GET` | `/v1/models/{id}` | one model, aliases resolved |
| `GET` | `/v1/quota` | per-account, per-model remaining quota |
| `GET` | `/v1/accounts` | serving/cooldown/enabled state per account |
| `POST` | `/chat` | `{prompt} -> {response}` convenience endpoint |
| `POST` | `/v1/chat/completions` | OpenAI-compatible, streaming and tools |

### Chat completions

Accepted request fields: `model`, `messages` (including the `system` role), `temperature`,
`top_p`, `max_tokens`, `max_completion_tokens`, `stop` (string or array), `stream`,
`stream_options.include_usage`, `tools`, `tool_choice`, and `extra_body` for raw Gemini
passthrough fields.

### Error shape

```json
{"error": {"message": "...", "type": "not_found_error", "code": "model_not_found"}}
```

| Status | Code | Cause |
|---|---|---|
| 401 | `invalid_api_key` | missing or wrong proxy token |
| 401 | `credentials_missing` / `credentials_invalid` | saved login removed or unreadable |
| 401 | `refresh_rejected` | Google refused the token refresh; sign in again |
| 404 | `model_not_found` | requested model is not served |
| 429 | `quota_exhausted` | every account is in cooldown |
| 503 | `no_accounts` | no enabled account is available |

---

## Models

| Served id | Experience | Notes |
|---|---|---|
| `gemini-3.6-flash` | `chat_agent_mode_flash` | agent mode, thinking enabled |
| `gemini-3.5-flash-lite` | `chat_agent_mode_flash_lite` | fastest and cheapest |

The backend selects the model from the `aicode.experience` field, not from the model name, so the
proxy injects that mapping on every call.

Accepted aliases while `LegacyAliases` is enabled:

| Alias | Resolves to |
|---|---|
| `gemini-3-flash-preview` | `gemini-3.6-flash` |
| `gemini-3.6-flash-preview` | `gemini-3.6-flash` |
| `gemini-3-6-flash` | `gemini-3.6-flash` |
| `gemini-3.5-flash` | `gemini-3.6-flash` |
| `gemini-flash` | `gemini-3.6-flash` |
| `gemini-2.5-flash` | `gemini-3.5-flash-lite` |
| `gemini-3.5-flash-lite-preview` | `gemini-3.5-flash-lite` |

Turning `LegacyAliases` off rejects the alias names with `404 model_not_found` while the canonical
ids keep working.

---

## Rotation in detail

Sign-in uses the Android Studio OAuth client (PKCE, `access_type=offline`) over a loopback
redirect. The listener binds a pre-probed free port on `127.0.0.1` with the callback path
`/CALLBACK_AUTH` — port 0 cannot be used, because the redirect URI must be known before the
browser opens. Credentials are written atomically, and the access token refreshes automatically
5 minutes before expiry.

When Google reports exhaustion:

- `RESOURCE_EXHAUSTED` / HTTP 429 always rotates.
- Any HTTP 401/403 rotates too — including the `PERMISSION_DENIED` "Verify your account to
  continue" gate Google puts on some accounts. If every account fails the same way, the client
  gets the real upstream error (401/403 with its message) rather than a generic quota 429.
- The cooldown honours the `retry-after` trailer when present but is always clamped to
  `AccountCooldownSeconds` at minimum and 3600 s at maximum.

| Strategy | Behaviour | Best for |
|---|---|---|
| `RoundRobin` | Each request advances to the next usable account. | Even wear across accounts. |
| `HighestRemainingQuota` | Ranks by observed headroom, fed back from successful quota reads. | Making the fullest account last longest. |
| `SequentialFailover` | One account serves until used up, then the next in list order. | Predictable behaviour, one account at a time. |

`SequentialFailover` is deterministic: the order is always the account list order, never random,
so the same setup behaves the same way across runs.

---

## Build from source

```bash
dotnet build -c Debug
```

Expect `0 Warning(s) / 0 Error(s)`.

### Publish

```bash
# Windows single exe
dotnet publish -c Release -r win-x64 -o publish/win-x64

# Linux single binary
dotnet publish -c Release -r linux-x64 -o publish/linux-x64
```

The project sets `PublishSingleFile`, `SelfContained`, and
`IncludeNativeLibrariesForSelfExtract`, so Skia and HarfBuzz are bundled inside each executable.
A correct publish is **one file** per platform:

```
publish/win-x64/AiStudioProxy.exe     (~55 MB)
publish/linux-x64/AiStudioProxy       (~55 MB)
```

The Release configuration also sets `DebugType=embedded`, so debug symbols live inside the
binary rather than in a sibling `.pdb`. Stack traces keep line numbers and the output folder
stays clean.

If the output contains `libSkiaSharp.so`/`libHarfBuzzSharp.so` next to the binary, the native
libraries were not embedded — that build is a folder, not a single file.

> The Windows build fails with `MSB3027 / MSB3021` if the app is already running: Windows holds a
> lock on the exe. That is a file lock, not a compilation error. Stop the process and rebuild.

### Package the .deb (Linux)

```bash
# staging tree
mkdir -p pkg/DEBIAN pkg/opt/aistudioproxy pkg/usr/bin pkg/usr/share/applications
cp publish/linux-x64/AiStudioProxy pkg/opt/aistudioproxy/
# ... wrapper script, .desktop entry, icons, control file ...
dpkg-deb --build pkg aistudioproxy_0.2.3_amd64.deb
```

The package requires only glibc 2.17+, the X11 stack, `libfontconfig1`, and either OpenSSL 1.1
or 3.x — so one `.deb` installs on Ubuntu 18.04, 20.04, 22.04, 24.04 and later.

### Project layout

```
AiStudioProxy.csproj          build settings, single-file publish, version
Program.cs                    entry point, DI container, single-instance guard
App.axaml(.cs)                theme resources, shutdown hook
Services/
  ProxyServerService.cs       Kestrel host, routes, SSE writer
  AicodeBackend.cs            gRPC client, request building, error mapping
  AccountManagerService.cs    pool, rotation strategies, cooldowns, quota feedback
  GoogleAuthService.cs        OAuth PKCE loopback flow, token refresh
  AppSettingsService.cs       settings load/save, clamping, defaults
  GeminiConvert.cs            OpenAI <-> Gemini message conversion
  ProtobufJson.cs             protobuf <-> JsonNode
  SecureStorageService.cs     DPAPI (Windows) / AES-GCM (Linux) credential protection
  StartWithWindows.cs         autostart: registry Run key / XDG autostart entry
ViewModels/                   MVVM layer, no Avalonia types in view models
Views/                        MainWindow, Accounts, Logs, Settings, About
Protos/                       upstream service definitions
```

---

## Troubleshooting

| Symptom | Cause | Fix |
|---|---|---|
| `503 no_accounts` | no enabled account | add an account, or wait out the cooldown |
| `401 invalid_api_key` | token mismatch | copy the token from the footer |
| `404 model_not_found` | unsupported model id | use a served id from `/v1/models` |
| Startup fails, port in use | another process owns the port | change the port in Settings |
| Sign-in completes, no account appears | Google returned an HTML block page | the network path to Google sign-in is filtered |
| `403` on every account | Google throttling the frontend | wait a few minutes; the pool will recover |
| Linux: window does not appear | no system tray / XWayland missing | run `aistudioproxy` from a terminal and check the output |
| Linux: apt refuses the `.deb` | missing base packages on very old distros | use Ubuntu 18.04+ or install the listed deps manually |
| Build fails with `MSB3027` | the previous exe is still running | stop the process and rebuild |

---

## Disclaimer

This project is **not affiliated with, endorsed by, or supported by Google**. It talks to Google
services using an OAuth client that ships with Android Studio, which means it operates under
Google's terms for that product, not under a separate API agreement.

Use it with accounts you own, at your own risk, and respect Google's Terms of Service and quota
limits. The authors are not responsible for account restrictions that result from misuse. If you
need guaranteed throughput or commercial terms, use the official Gemini API.

---

## License

MIT — see [LICENSE](LICENSE).

---

<div align="center">

**Built by TSCSAM**

[YouTube](https://www.youtube.com/@TSCSAM) · [Instagram](https://www.instagram.com/tscsam.dev) · [Telegram](https://t.me/tscsam) · [GitHub](https://github.com/TSCSAM-DEV) · [DigitKey](https://digitkey.online)

</div>

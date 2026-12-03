# AI Studio Proxy v0.2.3

A stability release. It fixes the two problems that made an agent client feel unreliable —
saying a file was written when nothing happened, and burning tokens on every step — plus the
account-rotation bug that made all of them worse.

## Downloads

| File | Platform | Size |
|---|---|---|
| `AiStudioProxy.exe` | Windows 10 (1809+) / 11, x64 | ~56 MB |
| `aistudioproxy_0.2.3_amd64.deb` | Ubuntu 18.04 / 20.04 / 22.04 / 24.04+ and any Debian-based distro with glibc 2.17+, x64 | ~48 MB |
| `AiStudioProxy` (raw binary) | Linux x64, portable — run it directly if you prefer no install | ~55 MB |

**Windows:** download the exe and double-click. That is the whole install.

**Ubuntu/Debian:**

```bash
sudo apt install ./aistudioproxy_0.2.3_amd64.deb
```

## What was broken and what changed

### "It says it created the file, but there is no file"

Four separate causes, all fixed:

1. **A failed tool call looked like a normal finish.** When Google ends a turn with
   `MALFORMED_FUNCTION_CALL` or `UNEXPECTED_TOOL_CALL` the response carries no text and no
   call. That was mapped to `finish_reason: stop`, so the agent believed the model had
   finished cleanly and reported success. Both reasons now return `502` with
   `code: malformed_tool_call`, and the client retries instead of lying.
2. **Parallel tool calls were rejected on replay.** Google signs only the first `functionCall`
   of a turn. The signature cache skipped unsigned siblings, so the next request failed with
   `INVALID_ARGUMENT ... missing a thought_signature ... position 2`. The turn's signature is
   now stamped onto every sibling.
3. **Tool names were sanitized on the way out but not on the way back.** A declaration went
   upstream as `default_api_write_file` while the echoed call still said
   `default_api:write_file`, which Google treated as an undeclared function. Declaration,
   echoed call and `functionResponse` now use the same safe spelling, and the reverse map is a
   `ConcurrentDictionary` so parallel requests cannot corrupt it.
4. **A conversation ending on a model turn was rejected.** That is exactly what a client sends
   when it retries after an aborted generation. The proxy now appends a minimal `Continue.` user
   turn — unless the trailing turn still has unanswered tool calls, which is a real client bug
   and must not be papered over.

### High token consumption

The Android Studio experiences default to `thinkingLevel: HIGH`, which spends 100–250 thinking
tokens even on a one-word answer. Worse, Google counts those tokens again in the *prompt* of the
next turn, so an agent that replays the history pays for them twice.

- The proxy now sends `thinkingLevel: LOW` by default. Measured on the same three-turn
  file-creation task: **948 tokens at LOW vs 1307 at HIGH**, with zero thinking tokens and
  identical tool-call accuracy.
- `reasoning_effort` in a request overrides the setting per call.
- New Settings controls: **Thinking level** and **Stream thinking as reasoning_content**.

### Account rotation silently stopped working

`MapRpcException` built its lookup key with `StatusCode.ToString().ToUpperInvariant()`
(`PERMISSIONDENIED`) against a table keyed with underscores (`PERMISSION_DENIED`). Ten of the
sixteen failure codes — including `PERMISSION_DENIED` and `RESOURCE_EXHAUSTED` — fell through to
`502`, so `ShouldRotate` never saw a `403` or `429` and one broken account kept serving the same
error to every request. The mapping is now a `switch` on the enum, which cannot drift.

Also in the streaming path: a metadata-only frame used to count as "already delivered", which
blocked rotation for no reason. Only a frame carrying text, a thought, a tool call or inline data
counts now.

### Under the hood

- The signature cache is lock-guarded; it is read and written by every parallel request.
- The tool-name reverse map is bounded so a pathological client cannot grow it forever.

## Verify it yourself

The regression suite that accompanies this release runs 50 checks against the real types
(mapping, rotation decisions, signature sibling stamping, name symmetry, thinking config,
broken-tool-call detection, stream payload classification, and a 16-worker concurrency stress
test). It fails on 0.2.2 and passes on 0.2.3. The end-to-end test boots the real proxy server,
runs a three-turn SSE tool loop with ZCode-style `default_api:` names, and asserts that both
files exist on disk with the right contents.

## Upgrade / uninstall

```bash
# upgrade: install the newer .deb over the old one
sudo apt install --reinstall ./aistudioproxy_0.2.3_amd64.deb

# uninstall (keeps your user data in ~/.local/share/AiStudioProxy)
sudo apt remove aistudioproxy
```

Settings and accounts survive the upgrade. `ThinkingLevel` defaults to `LOW` on an existing
install the first time the new build loads its settings file.

## Checksums (SHA-256)

```
abb79dc5c0ed60c9d9d6dd8f08a160e8ff64aeda8501252ea85509d23deade08  AiStudioProxy
5d0d851baaa1a732d85dc2725bacbb4c34dc93c23c18f76e92d5b4793a40c53c  AiStudioProxy.exe
c42a7756259dfcfd0760722c5d468cb1fa298f4ebed574494af7fba2600eda31  aistudioproxy_0.2.3_amd64.deb
```

---

**Built with .NET 8 and Avalonia.** MIT licensed. Not affiliated with or endorsed by Google —
see the README disclaimer before use.

[YouTube](https://www.youtube.com/@TSCSAM) · [Instagram](https://www.instagram.com/tscsam.dev) ·
[Telegram](https://t.me/tscsam) · [GitHub](https://github.com/TSCSAM-DEV) · [DigitKey](https://digitkey.online)

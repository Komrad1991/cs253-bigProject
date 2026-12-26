# Tool output sanitizer

Some Windows console programs, `wsl.exe` in particular, write UTF-16 output.
When a tool captures that output as raw bytes, the stored text is full of NUL
bytes and stray C0 control characters. Model providers reject such a request
with HTTP 400 (`INVALID_REQUEST`), and because the whole transcript is resent on
every step, a single poisoned result breaks every later message in the session.

This plugin cleans that text at two points:

- **New tool results** — `tools/post-execute` rewrites text blocks before the
  result is committed, so the transcript never stores control characters.
- **Existing history** — `agent/pre-step` rewrites the messages of a step, so a
  session that was already poisoned can continue instead of failing forever.

## Repair

A text block that contains control characters is split into lines. Each damaged
line is first tried as raw UTF-16LE and UTF-16BE bytes, because that is exactly
what a mis-decoded console capture is. If the decoded candidate still looks
broken (replacement characters, further controls), the plugin falls back to
deleting the control characters and keeps the rest of the text. Undamaged text
is never touched.

## Configuration

```yaml
- id: tool-output-sanitizer
  name: '@local/dsh-tool-output-sanitizer'
  config:
    repairUtf16: true
    maxScanChars: 400000
```

- `repairUtf16` — try to decode mis-captured UTF-16 output. Defaults to `true`.
- `maxScanChars` — larger text blocks still lose their control characters, but
  are not searched for a UTF-16 form. Defaults to `400000`.

## Repairing sessions recorded before the plugin existed

The pre-step hook only sees the messages a step adds, not the whole stored
transcript, so a session already written with control characters must have its
log rewritten once:

```powershell
$env:ELECTRON_RUN_AS_NODE = '1'
& $env:DSH_NODE_EXECUTABLE scripts\repair_session_log.mjs `
  "C:\Users\<you>\.dsh\sessions\<workspace>\<session>\session.v4.jsonl.zstd"
```

The script sanitizes text and reasoning blocks, keeps a `*.bak-<timestamp>`
copy of the original, and prints how many blocks it changed.

## Limitations

The plugin removes characters that break a request; it cannot reconstruct text
that was already lost before it arrived. Excessively long blocks fall back to
plain stripping.

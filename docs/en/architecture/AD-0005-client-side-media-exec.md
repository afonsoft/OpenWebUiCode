# AD-0005 — Client-side voice and code execution

> 🇧🇷 [Versão em português](../../pt/architecture/AD-0005-client-side-media-exec.md)

## Status

Updated on 2026-12-21 — the client-side decision remains valid as the path
without extra infrastructure, but it no longer describes the complete system:
server-side/hosted surfaces already exist for audio, Jupyter/terminal and PTY.

## Context

Upstream offers STT/TTS through remote providers (Whisper, OpenAI, Azure) and
code execution through Jupyter/Open Terminal — both may require extra
infrastructure. The original decision of this fork was to privilege a zero-cost
client-side path, degrading silently when the browser does not offer support.

## Decision

Keep the **browser-first** path as baseline:

- **STT/TTS/Call** — Web Speech API (`js/audio.js`), without provider cost and
  without sending audio to the server.
- **JS** — Web Worker (`js/codeexec.js`).
- **Python** — Pyodide WASM (`js/py-worker.js`).

In addition to this baseline, the product now also offers configurable surfaces:

- **Server-side STT/TTS** — `AudioEndpoints` integrates external providers (for
  example Whisper for STT and ElevenLabs/Azure for TTS) when configured.
- **Python/Jupyter** — the client can use a Jupyter server registered by the
  admin through an authenticated proxy; local spawn is configurable on the host.
- **Terminal PTY** — the Web IDE uses embedded PTY sessions multiplexed over
  WebSocket, isolated by user/workspace and feature-flagged.

## Consequences

- Positive: browser-first mode continues to work without extra infrastructure
  and inside the PWA shell; deployments that need higher fidelity can enable
  providers/server-side under administrative control.
- Trade-off: Web Speech STT depends on Chromium/Safari; Whisper, Jupyter and
  PTY bring operational and security requirements that do not exist in the
  purely client-side path.

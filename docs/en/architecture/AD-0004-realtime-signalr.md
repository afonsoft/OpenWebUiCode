# AD-0004 — Realtime through SignalR `/ws`; SSE for chat streaming

> 🇧🇷 [Versão em português](../../pt/architecture/AD-0004-realtime-signalr.md)

## Context

Upstream uses Socket.IO for realtime channels and SSE/WebSocket for completions.
In .NET the choice was between raw WebSocket, SignalR or SSE.

## Decision

- **SignalR** `Hub` at `/ws` for channels: `message:new`, `typing`,
  `presence` events — scales from 1 user to N members without a polling loop.
- **SSE** for `/api/chat/completions` and channel completions — unidirectional
  token streaming does not need a full-duplex channel.

## Consequences

- Positive: reconnection and transport negotiation for free in the Blazor client;
  SSE remains simple and debuggable with `curl`.
- Trade-off: in-process SignalR (single-instance); scale-out would require a
  Redis backplane — documented as a multi-instance pending item.

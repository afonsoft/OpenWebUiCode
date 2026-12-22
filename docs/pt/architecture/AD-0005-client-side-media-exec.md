# AD-0005 — Voz e execução de código no cliente

> 🇺🇸 [English version](../../en/architecture/AD-0005-client-side-media-exec.md)

## Status

Atualizado em 2026-12-21 — a decisão client-side continua válida como caminho
sem infraestrutura extra, mas não descreve mais o sistema completo: já existem
superfícies server-side/hospedadas para áudio, Jupyter/terminal e PTY.

## Context

Upstream oferece STT/TTS por provider remoto (Whisper, OpenAI, Azure) e execução
de código via Jupyter/Open Terminal — ambos podem exigir infraestrutura extra.
A decisão original deste fork foi privilegiar um caminho client-side de custo
zero, degradando silenciosamente quando o navegador não oferece suporte.

## Decision

Manter o caminho **browser-first** como baseline:

- **STT/TTS/Call** — Web Speech API (`js/audio.js`), sem custo de provider e sem
  envio de áudio ao servidor.
- **JS** — Web Worker (`js/codeexec.js`).
- **Python** — Pyodide WASM (`js/py-worker.js`).

Além desse baseline, o produto agora também oferece superfícies configuráveis:

- **STT/TTS server-side** — `AudioEndpoints` integra providers externos (por
  exemplo Whisper para STT e ElevenLabs/Azure para TTS) quando configurados.
- **Python/Jupyter** — o cliente pode usar um servidor Jupyter cadastrado pelo
  admin via proxy autenticado; spawn local é configurável no host.
- **Terminal PTY** — a Web IDE usa sessões PTY embutidas e multiplexadas por
  WebSocket, isoladas por usuário/workspace e feature-flagged.

## Consequences

- Positive: o modo browser-first continua funcionando sem infra extra e dentro
  do shell PWA; deployments que precisam de maior fidelidade podem habilitar
  providers/server-side sob controle administrativo.
- Trade-off: STT via Web Speech depende de Chromium/Safari; Whisper, Jupyter e
  PTY trazem requisitos operacionais e de segurança que não existem no caminho
  puramente client-side.

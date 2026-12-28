# Environment Inventory — AI Coding CLI Agents

**Host:** Ubuntu ARM64 VPS (`aarch64`)
**Analysis date:** 2026-12-21
**Mode:** read-only static/runtime-help inspection. No installed binaries, configs, or credentials were modified. Credential-bearing files were inventoried by path/type only; values were not read into this report.

## Inventory table

| Agent | Version observed | Binary / entrypoint path | Runtime / language evidence | Source readability | Config / cache directories observed |
|---|---:|---|---|---|---|
| Claude Code | `2.1.354 (Claude Code)` | Launcher symlink: `/home/ubuntu/.nvm/versions/node/v24.22.1/bin/claude` → `/home/ubuntu/.nvm/versions/node/v24.22.1/lib/node_modules/@anthropic-ai/claude-code/bin/claude.exe` | npm package `@anthropic-ai/claude-code@2.1.354`; ELF64 aarch64 dynamically linked executable, **not stripped**, 350,545,480 bytes. Embedded strings reference Bun module/transpiler/runtime machinery, indicating a Bun-compiled single-file application. SHA-256 `55193c39ec51dd1c4629b69717761f1ce4ff2fa1f119f8d9d99e5a23c27546ef`. | Compiled/bundled binary. Package also contains plain-text `cli-wrapper.cjs`, `install.cjs`, `sdk-tools.d.ts`, but core application logic is embedded in `claude.exe`; no plain JS application tree. | `~/.claude/` (470 MiB): settings, permissions, hooks, agents, skills, sessions, projects, cache, plugins. Credential-bearing paths exist (`~/.claude/.credentials.json`) and were not opened. |
| Codex CLI | `codex-cli 0.179.0` | Launcher: `/home/ubuntu/.nvm/versions/node/v24.22.1/bin/codex` → `/home/ubuntu/.nvm/versions/node/v24.22.1/lib/node_modules/@openai/codex/bin/codex.js`; native target selected by launcher: `/home/ubuntu/.nvm/versions/node/v24.22.1/lib/node_modules/@openai/codex/node_modules/@openai/codex-linux-arm64/vendor/aarch64-unknown-linux-musl/bin/codex` | npm package `@openai/codex@0.179.0`; plain Node.js launcher (9,290 bytes) chooses `aarch64-unknown-linux-musl` and execs/spawns the native binary. Native binary is statically linked ELF64 aarch64, stripped, 309,405,088 bytes. Embedded panic/debug paths reference Rust crates under `.cargo-home/registry`, establishing Rust implementation. SHA-256 `ee3d5dc0b4aa3dd3ad758d580b91dac0e88a464d24e49c4e506d965969bbf6ac`. | Launcher is plain readable JS; core agent is compiled Rust binary, stripped. Ancillary files include `codex-path/rg` and separate `codex-code-mode-host` binary. | `~/.codex/` (129 MiB): `config.toml`, hooks, prompts, plugins, skills, sessions, shell snapshots, SQLite state/history/log DBs, cache. `auth.json` exists and was not opened beyond key-shape redaction. |
| Antigravity CLI (`agy`) | `1.6.1` | `/home/ubuntu/.local/bin/agy` (no `antigravity` executable on PATH) | ELF64 aarch64 PIE dynamically linked executable, stripped, 347,755,496 bytes. Embedded symbols/strings reference `google3/..._go_proto` and Go-style generated protobuf names, establishing Go implementation. SHA-256 `c32b066ef5848426612943928e3c75d1fff754600c35257762bde95b56461110`. | Compiled stripped Go binary. No application source tree found in the installation path; useful plaintext evidence exists in runtime-installed skills/plugins/logs under the config/cache roots. | `~/.antigravity/` (12 MiB; skills), `~/.config/antigravity/` (`config.json`, credential-user-scope file), `~/.gemini/antigravity-cli/` (~1 GiB; `AGENTS.md`, builtin skills/plugins, history, conversation summaries DB, extensive logs). |
| Devin CLI | `devin 3000.17.27 (42de450d5a72)` | `/home/ubuntu/.local/bin/devin` → `/home/ubuntu/.local/share/devin/cli/_versions/3000.17.27/bin/devin` | ELF64 aarch64 statically linked executable, stripped, 236,206,816 bytes. Embedded paths reference Rust crates in `/usr/local/cargo/registry/src/pkg.cognition.build-*` (tokio, rusqlite, clap, hyper-util), establishing Rust implementation. SHA-256 `0e201342e145e8e579d9c9bb646159d27088a0e53edb55db1bc243701fab8db3`. | Compiled stripped Rust binary. However the installation ships readable documentation under `/home/ubuntu/.local/share/devin/cli/_versions/3000.17.27/share/devin/` plus man pages and a `distribution` marker. | `~/.config/devin/` (35 MiB; config, rules/knowledge/skills/hooks/MCP config), `~/.devin/` (20 MiB), `~/.local/share/devin/` (~7.1 GiB including CLI versions, daemon/session/plugin caches). |

## Runtime / installation evidence

Observed runtime versions and command paths:

```text
host_arch=aarch64
node=v24.22.1
npm_root_global=/home/ubuntu/.nvm/versions/node/v24.22.1/lib/node_modules
python=Python 3.12.3
claude --version => 2.1.354 (Claude Code)
codex --version => codex-cli 0.179.0
agy --version => 1.6.1
devin --version => devin 3000.17.27 (42de450d5a72)
```

Relevant executable format observations:

```text
claude.exe: ELF 64-bit LSB executable, ARM aarch64, dynamically linked, not stripped
codex:      ELF 64-bit LSB executable, ARM aarch64, statically linked, stripped
agy:        ELF 64-bit LSB pie executable, ARM aarch64, dynamically linked, stripped
devin:      ELF 64-bit LSB executable, ARM aarch64, statically linked, stripped
```

## Command surface evidence captured

Read-only `--help` output was captured for all four agents into scratch files under `/tmp/re-analysis/help/` during analysis. Important command-surface facts used later in this specification set:

- Claude Code exposes session/model/permission flags, MCP config, agents, background sessions, output formats, effort controls, hooks/plugins-related flags, and sandbox/permission bypass flags.
- Codex CLI exposes `exec`, `review`, `mcp`, `plugin`, `app-server`, `remote-control`, `sandbox`, `doctor`, session archive/fork/resume, feature flags, cloud mode, profiles, images, sandbox modes, and output controls.
- Antigravity (`agy`) exposes `--mode` (`accept-edits`, `auto`, `plan`), `--sandbox`, `--effort`, `--input-format` / `--output-format` including `stream-json`, structured-output `--json-schema`, ACP stdio server, MCP/plugin management, shared server, remote agents/control, and a local Web UI hub.
- Devin CLI exposes permission modes (`normal`, `accept-edits`, `smart`, `dangerous`, `autonomous`), process model (`daemon`, `in-process`), sandboxed exec processes, cloud/local sessions, MCP/rules/skills/plugins/models commands, ACP server over stdio, background daemon, export/resume/print, and workspace trust.

## Notes and limitations

1. `agy` is the installed Antigravity command name on this VPS; no `antigravity` executable was present on `PATH`.
2. Static binary inspection can establish implementation language, command surface, embedded strings, protocol constants, and selected schemas. It cannot fully reconstruct all runtime branches for stripped binaries; those cases are marked `[INFERRED]` in the teardown matrix.
3. REA binary inspectors in the installed release impose a 268,435,456-byte input cap. Codex and `agy` exceeded that cap, so those two binaries were analyzed through non-mutating help/runtime probes and strings/protobuf-symbol mining rather than REA decompilation; Devin Rust metadata and Claude artifact identity were inspectable but not full control-flow recovery.
4. SQLite state/history databases were identified but not dumped wholesale. They may contain user conversation content and are treated as sensitive artifacts.
5. Files named `auth.json`, `.credentials.json`, `credential-user-scope`, or equivalent are credential-bearing and are referenced only by path, never by value.

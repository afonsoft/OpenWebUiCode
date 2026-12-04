# SPEC-20261204-persistent-shell-sessions

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `persistent-shell-sessions` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/Devin-20261204-persistent-shell-sessions` |
| Ticket | `[sem Issue — usuário aprovou implementação direta em sequência]` |
| Status | `Completed` |

## 1. User Story

**As a** usuário do agente de codificação
**I want** comandos `shell_exec` foreground reutilizarem uma sessão shell viva por run/workdir
**So that** `cd`, `export`, `source .venv`, funções e setups encadeados persistam entre chamadas sem que o modelo precise repetir o ambiente em cada comando.

**Problem context:**
`shell_exec` cria um processo novo por chamada (`/bin/sh -c`). Isso torna workflows comuns de codificação frágeis e verbosos: entrar em diretório, ativar virtualenv, exportar variáveis, definir funções e preparar ferramentas precisam ser refeitos em uma única linha. oh-my-pi mantém sessões shell vivas entre calls. A análise comparativa aprovada em 2026-12-04 classificou esta como a prioridade 5 depois de diagnósticos pós-edição, edição resiliente, LSP mutation e structured output — todos já entregues.

## 2. Scope

**In scope:**
- Sessões shell persistentes para execuções foreground de `shell_exec`.
- Parâmetros opcionais `persistent` (default `true`), `session` (default `default`) e `reset` (default `false`).
- Identidade isolada por usuário, run/chat de execução, workspace e nome da sessão.
- Preservação de cwd, variáveis exportadas, funções shell e estado produzido por `source`/ativação de ambientes.
- Serialização de comandos concorrentes na mesma sessão.
- Exit code real do comando, saída combinada truncada e mascaramento de secrets equivalentes ao fluxo atual.
- Lifecycle seguro: reset explícito, recuperação de shell morto, timeout, TTL de idle e cap de processos.
- Compatibilidade com sandbox quando habilitada.
- Testes NUnit cobrindo persistência, isolamento, reset, compatibilidade e concorrência.

**Out of scope:**
- TTY interativo/REPL ou emulação completa de terminal.
- Persistência de sessões após restart do processo da aplicação.
- Mudanças no cliente/SSE além do payload estruturado já existente de tools.
- Alteração do sistema de jobs duráveis (`background`, `wait_for`, `job_output`, `job_kill`).
- Pool compartilhado entre usuários ou workspaces distintos.
- Suporte a shells específicos além de `/bin/sh` nesta v1.

## 3. Technical Context

**Where the change happens:** `shell_exec` em `OpenWebUI.Infrastructure`, com um serviço interno de sessões persistentes registrado em DI e integração mínima ao runner/sandbox existente. Sem migration de banco: sessões são efêmeras e ficam em memória.

**Files to read before implementing:**
- `CLAUDE.md`, `.claude/rules/global-rules.md`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ChatProcessRunner.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/IBuiltinChatTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolContext.cs`
- `src/OpenWebUI.Infrastructure/Sandbox/SandboxExec.cs`
- `src/OpenWebUI.Infrastructure/Sandbox/SandboxedProcessRunner.cs`
- `src/OpenWebUI.Infrastructure/Sandbox/BwrapBuilder.cs`
- `src/OpenWebUI.Infrastructure/Sandbox/SandboxScope.cs`
- `src/OpenWebUI.Infrastructure/Sandbox/NetworkProxyFilter.cs`
- `src/OpenWebUI.Api/Program.cs`
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs`

**Files to create or modify:**
```text
src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/PersistentShell*.cs (novo serviço interno)
src/OpenWebUI.Infrastructure/Sandbox/* (somente o mínimo para shell vivo confinado)
src/OpenWebUI.Api/Program.cs
tests/OpenWebUI.Api.Tests/
```

## 4. Requirements

### RF-001: Execução stateful foreground
- **Description:** comandos foreground de `shell_exec` executam por default em uma sessão `/bin/sh` viva e reutilizável.
- **Input → Output:** `export FOO=bar` seguido de `printf "$FOO"` na mesma sessão → `bar`; `cd subdir` seguido de `pwd` → cwd persistente.
- **Rules:** cwd, variáveis de ambiente exportadas, funções shell e efeitos de `source` persistem dentro da mesma sessão; comandos completos e com erro de sintaxe/execução não podem quebrar a detecção de término da chamada seguinte.

### RF-002: Contrato da tool
- **Description:** `shell_exec` aceita `persistent`, `session` e `reset` opcionais sem alterar chamadas antigas.
- **Rules:** `persistent` default `true`; `session` default `default`, máximo 64 chars, somente `[A-Za-z0-9._-]`; `reset=true` encerra e recria a sessão antes de executar. Valores inválidos retornam erro antes de executar.
- **Rules:** `background=true` ou `wait_for` continuam usando jobs duráveis existentes e não consomem nem alteram a sessão persistente; combinar esses modos com `session`/`reset` explícitos é erro claro, nunca ignorado silenciosamente.

### RF-003: Identidade e isolamento
- **Description:** a chave da sessão inclui usuário, run quando disponível (senão chat/usuário), workspace normalizado e nome da sessão.
- **Rules:** usuários, runs, workspaces e sessões nomeadas distintas não compartilham estado; uma sessão nunca é reutilizada após mudança de workspace da mesma run.

### RF-004: Execução correta e serializada
- **Description:** cada comando é despachado para o shell vivo com delimitador interno único e imprevisível para o modelo, permitindo obter término e exit code reais.
- **Rules:** chamadas concorrentes na mesma sessão são serializadas; saída stdout/stderr é combinada, truncada em 16KB e passa pelo scrubber de secrets; o delimitador nunca aparece no texto/payload retornado.
- **Rules:** processos background iniciados dentro do shell podem continuar escrevendo depois do comando; nesse caso o resultado documenta que a saída tardia pode aparecer em chamadas seguintes. Para servidores/dev-servers, `background=true`/`wait_for` continua sendo o caminho recomendado.

### RF-005: Lifecycle e recuperação
- **Description:** o serviço controla criação, reuse, reset, morte, idle expiration e limite de sessões.
- **Rules:** shell morto é detectado e recriado na próxima chamada com indicador `shellReused=false`; `exit` dentro do comando encerra a sessão sem derrubar a aplicação; timeout mata a árvore da sessão e a próxima chamada recria o shell, sem fingir preservação de estado.
- **Rules:** idle TTL default de 30 minutos e cap global default de 64 sessões; ao estourar o cap, a sessão idle mais antiga é encerrada. Não há migration nem persistência em SQLite.

### RF-006: Compatibilidade e segurança
- **Description:** guards existentes continuam obrigatórios antes da execução.
- **Rules:** `CommandRiskClassifier`, secret-file guard, protected-branch guard, approval tier `Exec`, sandbox e mascaramento de secrets mantêm o comportamento atual. `persistent=false` executa o caminho one-shot atual e não cria sessão.
- **Rules:** `sudo_password` continua funcionando em modo persistente sem gravar a senha em disco/log/output; o texto/payload nunca ecoa a senha.

### RF-007: Sandbox
- **Description:** quando sandbox está habilitada e `shell_exec` não está excluída, a sessão persistente também nasce confinada pelo mesmo workspace/write-scopes/deny-reads/network policy.
- **Rules:** concessões de domínio feitas por `request_scope` durante a run passam a valer para comandos seguintes da sessão viva sem exigir reset; bwrap indisponível segue o fallback degradado existente com aviso explícito.

### RF-008: Observabilidade do resultado
- **Description:** o payload estruturado informa o modo persistente sem vazar estado sensível.
- **Rules:** incluir `persistent`, `session`, `shellReused`, `shellReset` e, quando aplicável, `shellExited`/`timedOut`; não incluir environment variables, cwd completo fora do workspace, secrets ou comandos digitados pelo usuário além do comportamento textual já existente.

## 6. Acceptance Criteria

- [x] **Given** uma run com sessão default **when** o primeiro comando exporta uma variável e o segundo a lê **then** o valor é retornado sem reexportar
- [x] **Given** uma sessão default **when** um comando faz `cd` para subdiretório e o seguinte roda `pwd` **then** o cwd persistido é retornado
- [x] **Given** duas sessões nomeadas distintas na mesma run **when** cada uma define valores diferentes **then** não há vazamento de estado entre elas
- [x] **Given** duas runs ou dois workspaces distintos **when** comandos usam o mesmo nome de sessão **then** os estados permanecem isolados
- [x] **Given** `persistent=false` **when** um comando exporta uma variável e o seguinte a lê **then** o comportamento legado one-shot é preservado
- [x] **Given** `reset=true` **when** uma sessão já possuía cwd/variáveis **then** a sessão é recriada e o estado anterior é descartado
- [x] **Given** um comando com erro de sintaxe ou exit code não-zero **when** outro comando é executado depois **then** a sessão continua utilizável e o exit code correto é retornado em cada chamada
- [x] **Given** duas chamadas paralelas para a mesma sessão **when** ambas executam comandos com saídas distintas **then** a execução é serializada e os resultados não misturam delimitadores/exit codes
- [x] **Given** um comando que excede timeout **when** a chamada termina **then** retorna timeout e a próxima chamada recria o shell sem afirmar que o estado persistiu
- [x] **Given** `background=true` ou `wait_for` **when** usados como antes **then** o fluxo de jobs duráveis permanece compatível e não altera a sessão foreground
- [x] **Given** sandbox habilitada **when** comandos persistentes executam **then** o confinamento/avisos permanecem consistentes com o fluxo one-shot

## 7. Task Plan

- [x] **T1 — Discovery:** confirmar lifecycle de `BuiltinToolContext`, sandbox e testes existentes de `shell_exec`.
- [x] **T2 — Session service:** implementar serviço interno de sessões persistentes com sentinel, serialização, timeout e cleanup.
- [x] **T3 — Tool contract:** adicionar `persistent`/`session`/`reset`, validação e integração no resultado estruturado.
- [x] **T4 — Sandbox:** adaptar o mínimo necessário para shell vivo confinado e concessões dinâmicas de domínio.
- [x] **T5 — Tests:** cobrir critérios e edge cases com NUnit, sem depender de provider real.
- [x] **T6 — Validation:** `dotnet build OpenWebUI.slnx` e testes NUnit focados/regressão verdes.
- [x] **T7 — PR:** abrir PR dedicado e atualizar a SPEC conforme entrega.

**Validation:** unit/integration tests; quality gate sem reduzir cobertura.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; PR dedicado por SPEC.
- Não alterar workflows do GitHub nem commitar secrets.
- Não persistir sessões em SQLite nem criar migration nesta v1.
- Não executar código arbitrário fora dos guards existentes; sandbox não pode ser contornada.
- Não logar senha sudo, secrets, environment ou conteúdo sensível.
- Sem expandir escopo; mudanças relevantes exigem atualizar a SPEC primeiro.

## 9. Definition of Done

- [x] Requisitos implementados.
- [x] Critérios cobertos por testes.
- [x] Edge cases tratados.
- [x] Build/testes locais verdes.
- [x] Guardrails respeitados.
- [x] Sem PII/tokens em logs.

## Open Questions / Pending Ambiguity

- Nenhuma. Direção e prioridade aprovadas pelo usuário na sequência da análise comparativa de coding agents em 2026-12-04.

## Delivered

- PR #840 merged into `main` on 2026-12-04.

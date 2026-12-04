# SPEC-20261204-dap-debugger

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `dap-debugger` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/Devin-20261204-dap-debugger` |
| Ticket | `[sem Issue — usuário aprovou implementação direta em sequência]` |
| Status | `Completed` |

## 1. User Story

**As a** usuário do agente de codificação
**I want** iniciar e controlar sessões reais de depuração pelo agente
**So that** eu possa inspecionar estado, breakpoints, stack e variáveis de programas em vez de depender apenas de logs e comandos shell.

**Problem context:**
A análise comparativa aprovada em 2026-12-04 classificou “debugger real via DAP” como prioridade 6, depois de shell sessions persistentes. O harness atual executa comandos e edita código, mas não possui uma abstração de depuração com lifecycle, breakpoints e inspeção estruturada. opencode/oh-my-pi mostram que controle de execução depurável reduz ciclos de tentativa/erro em falhas complexas.

## 2. Scope

**In scope:**
- Nova built-in tool `debug_session` para controlar sessões Debug Adapter Protocol (DAP) no workspace.
- Ações mínimas: `start`, `stop`, `status`, `continue`, `pause`, `step_over`, `step_into`, `step_out`, `breakpoints`, `stack`, `variables`, `evaluate` e `output`.
- Suporte inicial a adapter configurável por comando/args, com configuração por workspace/run; v1 não exige adapter embutido.
- Processo do adapter confinado pelo workspace e sujeito aos mesmos guards/approval tier de execução.
- Lifecycle efêmero em memória, com timeout/idle cleanup e recuperação de adapter morto.
- Saída estruturada com estado da sessão, thread/frame selecionado, breakpoints verificados e erro claro.
- Testes NUnit com adapter DAP fake controlado pelo teste.

**Out of scope:**
- UI visual de debugging no cliente.
- Suporte embutido a todos os runtimes/linguagens.
- Hot reload/edit-and-continue.
- Persistência de sessões após restart da aplicação.
- Debugging remoto fora do workspace ou escalation de privilégios.
- Integração com IDE/editor nesta v1.

## 3. Technical Context

**Where the change happens:** `OpenWebUI.Infrastructure/ChatTools`, com cliente DAP interno e serviço de lifecycle; registro em `OpenWebUI.Api/Program.cs`; testes em `tests/OpenWebUI.Api.Tests`.

**Files to read before implementing:**
- `.specs/SPEC-20261204-dap-debugger.md`
- `src/OpenWebUI.Infrastructure/ChatTools/IBuiltinChatTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolContext.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/CommandRiskClassifier.cs`
- `src/OpenWebUI.Infrastructure/Sandbox/SandboxScope.cs`
- `src/OpenWebUI.Api/Program.cs`
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs`

**Files to create or modify:**
```text
src/OpenWebUI.Infrastructure/ChatTools/Debug*.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/DebugSessionBuiltinTool.cs
src/OpenWebUI.Api/Program.cs
tests/OpenWebUI.Api.Tests/
```

## 4. Requirements

### RF-001: Lifecycle de sessão DAP
- **Description:** `debug_session` cria, consulta e encerra sessões DAP efêmeras associadas a usuário/run/chat/workspace/nome.
- **Rules:** `start` exige adapter configurado explicitamente (`adapterCommand`, com `adapterArgs` opcionais) e um launch/request JSON mínimo; sessões nomeadas default `default`; nomes seguem `[A-Za-z0-9._-]{1,64}`.
- **Rules:** usuários, runs/chats, workspaces e sessões nomeadas não compartilham estado; `stop` encerra adapter e debuggee sem afetar outras sessões; adapter morto vira erro claro e é removido.

### RF-002: Protocolo DAP mínimo correto
- **Description:** implementar framing `Content-Length` e mensagens request/response/event necessárias ao subset.
- **Rules:** initialize → launch/attach → configurationDone conforme adapter; responses casam por `request_seq`; eventos `stopped`, `continued`, `output`, `terminated` e `exited` atualizam estado; protocolo inválido ou adapter morto não trava a tool.
- **Rules:** timeout default curto para requests de controle; requests concorrentes na mesma sessão são serializados.

### RF-003: Breakpoints e stepping
- **Description:** suportar breakpoints por arquivo/linha e controle de execução.
- **Input → Output:** `breakpoints` recebe `{path, lines[]}` ou `{path, breakpoints:[{line,column?,condition?}]}` e retorna breakpoints verificados/mensagens do adapter.
- **Rules:** `continue`, `pause`, `step_over`, `step_into` e `step_out` exigem thread quando o adapter exigir; erros do adapter são propagados sem stack trace interno sensível.

### RF-004: Inspeção
- **Description:** inspecionar stack, variáveis e avaliar expressões no frame atual/selecionado.
- **Rules:** `stack` retorna frames estruturados com id/nome/path/line/column; `variables` resolve `variablesReference` até profundidade limitada; `evaluate` recebe expressão e opcionalmente frame/contexto; saída truncada e scrubbed.
- **Rules:** nunca retornar secrets ou environment completo por padrão; valores longos são truncados de forma previsível.

### RF-005: Segurança e compatibilidade
- **Description:** debugging é execução controlada e passa pelos guardrails existentes.
- **Rules:** approval tier no mínimo `Exec`; command do adapter passa por `CommandRiskClassifier`; paths devem permanecer no workspace, salvo path de adapter executável absoluto controlado; nenhum secret em argumentos/output/log.
- **Rules:** `debug_session` não bypassa sandbox nem guards de shell; quando exigir execução de debuggee, documentar que a política de rede/arquivo segue a sandbox disponível ou recusar configuração insegura.

### RF-006: Resultado estruturado e observabilidade
- **Description:** resultado textual útil para o modelo e payload estruturado completo.
- **Rules:** incluir `action`, `session`, estado (`initializing`, `running`, `stopped`, `terminated`, `exited`, `error`), `sessionReused` quando aplicável, `threadId`, `frameId` e dados específicos da ação; texto nunca inclui framing cru nem secrets.
- **Rules:** eventos de output do debuggee ficam disponíveis via `output` com truncamento e scrubbing equivalente ao shell.

## 6. Acceptance Criteria

- [x] **Given** um adapter DAP fake **when** `start` é chamado **then** initialize/launch/configurationDone ocorrem na ordem esperada e a sessão fica `running` ou `stopped` conforme eventos
- [x] **Given** duas sessões nomeadas ou runs distintas **when** adapters são iniciados **then** estados e processos permanecem isolados
- [x] **Given** um adapter fake **when** breakpoints são enviados **then** o request DAP correto é observado e respostas verificadas são retornadas
- [x] **Given** evento `stopped` com thread **when** `stack` é chamado **then** frames estruturados são retornados
- [x] **Given** frames fake **when** `variables` e `evaluate` são chamados **then** valores estruturados e truncados são retornados sem secrets
- [x] **Given** chamadas concorrentes na mesma sessão **when** requests são enviados **then** são serializadas sem respostas cruzadas
- [x] **Given** adapter que morre **when** a próxima ação é chamada **then** retorna erro claro e limpa a sessão sem derrubar a aplicação
- [x] **Given** nome inválido/path fora do workspace/args perigosos **when** validados **then** erro ocorre antes de iniciar processo
- [x] **Given** `stop` **when** uma sessão existe **then** adapter e processos filhos são encerrados e status seguinte não reutiliza estado morto
- [x] **Given** output grande do debuggee **when** `output` é chamado **then** é truncado e scrubbed sem framing DAP cru

## 7. Task Plan

- [x] **T1 — Discovery:** mapear subset DAP, guards e modelo de lifecycle consistente com shell sessions.
- [x] **T2 — DAP client:** implementar framing, correlação request/response, eventos e serialização.
- [x] **T3 — Session service:** implementar lifecycle, isolamento, timeout/cancelamento, cleanup e cap.
- [x] **T4 — Tool contract:** implementar `debug_session`, validação, payload estruturado e scrubbing.
- [x] **T5 — Tests:** criar adapter fake orientado por script e cobrir acceptance criteria.
- [x] **T6 — Validation:** `dotnet build OpenWebUI.slnx` e testes NUnit focados/regressão verdes.
- [x] **T7 — PR:** abrir PR dedicado e atualizar a SPEC conforme entrega.

**Validation:** unit/integration tests; quality gate sem reduzir cobertura.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; PR dedicado por SPEC.
- Não alterar workflows do GitHub nem commitar secrets.
- Não persistir sessões em SQLite nem criar migration nesta v1.
- Não executar código arbitrário fora dos guards existentes; debugger não pode virar bypass do shell.
- Não logar secrets, environment completo ou framing cru com dados sensíveis.
- Sem expandir escopo; mudanças relevantes exigem atualizar a SPEC primeiro.

## 9. Definition of Done

- [x] Requisitos implementados.
- [x] Critérios cobertos por testes.
- [x] Edge cases tratados.
- [x] Build/testes locais verdes.
- [x] Guardrails respeitados.
- [x] Sem PII/tokens em logs.

## Delivered

- Implementado em [PR #843](https://github.com/afonsoft/OpenWebUiCode/pull/843).

## Open Questions / Pending Ambiguity

- Nenhuma. Direção e prioridade aprovadas pelo usuário na sequência da análise comparativa de coding agents em 2026-12-04.

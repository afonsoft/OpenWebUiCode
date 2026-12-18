# SPEC-20261217-hook-sandbox

## 0. Metadata

| Field | Value |
|-------|-------|
| Feature | `hook-sandbox` |
| Type | Feature / Security |
| Stack | .NET 10 / ASP.NET Core / Linux bwrap |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797550742-hook-sandbox` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sessão |
| Status | Done |

## 1. User Story

**As a** administrador que habilita o sandbox de execução do OpenWebUiCode
**I want** hooks `command` de lifecycle também rodem dentro do mesmo confinamento
**So that** aprovar um hook não conceda implicitamente mais acesso ao host do que uma tool shell aprovada no mesmo workspace.

**Problem context:**
A fatia `hook-trust` impediu execução implícita de hooks de repositório, e a fatia anterior removeu a env herdada do servidor. Entretanto, depois de aprovado, um hook `command` ainda executa diretamente como o usuário do servidor. O sandbox já existente para `shell_exec`/jobs (`SPEC-20261031-sandboxed-exec`) não cobre hooks, deixando uma lacuna de confinamento exatamente no mecanismo de automação mais sensível. Esta SPEC fecha essa lacuna reutilizando `SandboxScope`, `BwrapBuilder` e `SandboxProxyServer`; ela não altera o modelo de trust nem cria uma UI nova.

## 2. Scope

**In scope:**

- Execução de hooks `command` via bubblewrap quando `Sandbox:Enabled=true` e bwrap estiver disponível.
- Reuso do escopo global `Sandbox:*` (`WriteScopes`, `DenyReads`, `AllowedDomains`, `Network`).
- Ambiente mínimo atual dos hooks preservado: `PATH` fixo + `OPENWEBUI_PROJECT_DIR/SESSION_ID/PROMPT_ID`; nenhuma env herdada do servidor entra no launcher nem no processo confinado.
- Pseudo-tool `lifecycle_hook` em `Sandbox:ExcludedTools` como escape hatch administrativo explícito para rodar hooks fora do sandbox.
- Degradação compatível com o sandbox existente: sem bwrap ou falha de spawn → execução direta, aviso em log e auditoria marcando que não houve confinamento.
- Auditoria `hook.decision` com metadados `sandboxed`/`sandboxMode` para hooks `command`.
- Documentação operacional EN/PT.

**Out of scope:**

- Mudança no default de `Sandbox:Enabled` ou instalação/distribuição do bwrap.
- Sandboxing de hooks `prompt` (não há processo filho; a avaliação LLM já roda no servidor).
- UI nova para configurar sandbox/hooks.
- Capability prompts granulares por hook ou aprovação de domínio específica de hook.
- Mudanças no hash/trust dos hooks.
- Sandbox no Windows/macOS.
- Mudanças em `.github/workflows/`.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/ChatTools/CommandHookRunner.cs` — escolha entre shell direto e `BwrapBuilder`, mantendo stdout/stderr separados do protocolo de hooks.
- `src/OpenWebUI.Infrastructure/ChatTools/LifecycleHookService.cs` — carrega `SandboxScope` uma vez por evento quando necessário e passa ao runner.
- `src/OpenWebUI.Infrastructure/ChatTools/HookDefinition.cs` — metadados opcionais de sandbox no outcome para auditoria.
- Testes em `tests/OpenWebUI.Api.Tests/`.

**Files to read before implementing:**

- `docs/specs/SPEC-20261031-sandboxed-exec.md`
- `docs/specs/SPEC-20261031-lifecycle-hooks.md`
- `src/OpenWebUI.Infrastructure/Sandbox/BwrapBuilder.cs`
- `src/OpenWebUI.Infrastructure/Sandbox/SandboxScope.cs`
- `src/OpenWebUI.Infrastructure/Sandbox/SandboxedProcessRunner.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/CommandHookRunner.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/LifecycleHookService.cs`
- `tests/OpenWebUI.Api.Tests/LifecycleHookTests.cs`
- `tests/OpenWebUI.Api.Tests/SandboxedExecTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261217-hook-sandbox.md
src/OpenWebUI.Infrastructure/ChatTools/CommandHookRunner.cs
src/OpenWebUI.Infrastructure/ChatTools/LifecycleHookService.cs
src/OpenWebUI.Infrastructure/ChatTools/HookDefinition.cs
tests/OpenWebUI.Api.Tests/LifecycleHookTests.cs
tests/OpenWebUI.Api.Tests/HookTrustTests.cs          (se o construtor/metadados exigirem)
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
README.md
README.pt-BR.md
```

## 4. Requirements

### RF-001: Hooks `command` entram no sandbox existente

- **Description:** Quando `Sandbox:Enabled=true`, todo hook `command` executado por `LifecycleHookService` recebe o `SandboxScope` da run e roda via `BwrapBuilder` se bwrap estiver disponível.
- **Rules:** workspace permanece rw; deny-reads/default deny e write scopes seguem `SandboxScope.LoadAsync`; a rede segue `Sandbox:Network`/`AllowedDomains` com o proxy interno; hooks `prompt` não mudam.
- **Input → Output:** hook `cat .env` dentro de workspace confinado → não lê o arquivo negado; hook `curl` para domínio fora da allowlist → passa pelo proxy/bloqueio existente.

### RF-002: Ambiente mínimo continua deny-by-default

- **Description:** O sandbox não reintroduz variáveis do servidor.
- **Rules:** o `ProcessStartInfo` do launcher bwrap é limpo; dentro do sandbox usa `--clearenv` e apenas `PATH` fixo + `OPENWEBUI_*` são injetados via `--setenv`.
- **Input → Output:** variável `OPENWEBUI_TEST_SECRET_SENTINEL` presente no servidor → indisponível no hook confinado; `OPENWEBUI_PROJECT_DIR` continua correto.

### RF-003: Exclusão administrativa explícita

- **Description:** `Sandbox:ExcludedTools` aceita a pseudo-tool `lifecycle_hook` para rodar hooks fora do sandbox.
- **Rules:** exclusão é global/administrativa, auditada como `excluded`, e não altera trust — hook de workspace continua exigindo hash aprovado.
- **Input → Output:** `Sandbox:ExcludedTools=["lifecycle_hook"]` → comando roda direto mesmo com sandbox enabled; auditoria marca `sandboxed=false`, `sandboxMode=excluded`.

### RF-004: Degradação segura e observável

- **Description:** Sem bwrap ou falha de spawn, o comportamento segue o runner existente: fallback direto sem abortar o hook.
- **Rules:** fallback gera log warning; auditoria marca `sandboxed=false` e modo `degraded` ou `spawn-fallback`; nunca executa duas vezes um hook que já rodou parcialmente no sandbox depois de iniciado com sucesso.
- **Input → Output:** bwrap ausente + sandbox enabled → hook executa direto, outcome normal, auditoria indica ausência de confinamento.

### RF-005: Auditoria do modo de execução

- **Description:** `hook.decision` inclui metadados de sandbox para hooks `command`.
- **Rules:** `sandboxed=true` quando bwrap foi usado; `sandboxMode` é `sandboxed`, `disabled`, `excluded`, `degraded` ou `spawn-fallback`; campos omitidos/permanecem compatíveis para hooks `prompt` e consumidores antigos.
- **Input → Output:** consulta dos eventos da run distingue execução confinada de fallback sem inferência externa.

### RF-006: Documentação operacional curta

- **Description:** Documentar que `Sandbox:Enabled` cobre hooks, o escape `lifecycle_hook` e a degradação sem bwrap.
- **Rules:** inglês e português; remover/ajustar a afirmação atual de que hooks não têm sandbox.

**Business rules / invariants:**

- Trust continua obrigatório para hooks de workspace/repo; sandbox não é substituto de aprovação.
- Nenhum hook pode ser executado duas vezes por causa de fallback.
- Nenhum secret ou env herdado do servidor pode entrar no hook confinado.
- stdout/stderr separados do protocolo de hooks não podem regredir para o formato combinado de `ChatProcessRunner`.

## 5. API Contract

Nenhum endpoint novo. `GET /api/v1/system/sandbox` continua reportando capabilities globais. Eventos `hook.decision` ganham campos opcionais:

```json
{
  "event": "PreToolUse",
  "hook": "/workspace/.openwebui/hooks.json",
  "type": "command",
  "decision": "approve",
  "sandboxed": true,
  "sandboxMode": "sandboxed",
  "latencyMs": 12
}
```

## 6. Acceptance Criteria

- [x] **Given** `Sandbox:Enabled=true` e bwrap disponível, **when** um hook `command` aprovado executa, **then** os argumentos do bwrap contêm `--clearenv`, bind do workspace e os `--setenv` mínimos.
- [x] **Given** a mesma configuração, **when** o servidor possui uma variável sentinel, **then** ela não aparece no ambiente do hook.
- [x] **Given** `Sandbox:Enabled=false`, **when** o hook executa, **then** o comportamento direto atual é preservado e a auditoria marca `disabled`.
- [x] **Given** `Sandbox:ExcludedTools` contém `lifecycle_hook`, **when** o hook executa, **then** ele roda fora do sandbox e a auditoria marca `excluded`.
- [x] **Given** sandbox enabled sem bwrap, **when** o hook executa, **then** há fallback direto único e auditoria `degraded`.
- [x] **Given** hook `prompt`, **when** sandbox está enabled, **then** ele segue o caminho LLM atual sem processo bwrap.
- [x] **Given** hook não confiável, **when** sandbox está enabled, **then** ele continua skipped como `untrusted` e nenhum processo é iniciado.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| bwrap fake/falha ao iniciar | executável inválido no PATH | fallback uma única vez + log/auditoria |
| comando que sai antes de ler stdin | `exit 0` | broken pipe continua não-fatal |
| hook server-account | `~/.config/openwebui/hooks.json` | também é confinado quando sandbox enabled, salvo `lifecycle_hook` excluded |
| timeout dentro do sandbox | comando longo | mata árvore e retorna timeout não-bloqueante |
| grants de domínio da sessão | `SandboxScope.GrantDomain(run.Id, ...)` | hook usa a mesma allowlist efetiva da run |

## 7. Task Plan (agent execution)

- [x] **T1 — Red runner:** testes de bwrap fake/ambiente/metadados falhando no `CommandHookRunner`.
- [x] **T2 — Green runner:** integrar `BwrapBuilder`+proxy mantendo stdout/stderr separados.
- [x] **T3 — Red service:** testes de `Sandbox:Enabled`, `lifecycle_hook` excluded, prompt inalterado e untrusted.
- [x] **T4 — Green service:** carregar escopo via `ConfigService`, auditar modo e passar ao runner.
- [x] **T5 — Docs/validação:** documentação EN/PT, build, testes focados, suíte ampla/cobertura.
- [x] **T6 — Done + PR:** abrir PR, corrigir CI/review e acompanhar pós-merge.

**7.1 Validation strategy**

| Type / Stack | Required evidence |
|---|---|
| **.NET** | Unit/integration tests de runner e lifecycle; build Release limpo; focused suite verde; full suite/coverage antes do PR ou evidência equivalente do CI. |
| **Security** | Teste prova que env do servidor não vaza; hook untrusted não spawna; fallback não executa duas vezes; scan de secrets limpo. |

## 8. Organization Guardrails

- **Branches:** nunca commit direto em `main`; usar `devin/1797550742-hook-sandbox`.
- **Workflows:** não modificar `.github/workflows/`.
- **Security:** não commitar secrets; testes usam sentinel fictício; não logar stdout/stderr arbitrário além do comportamento existente.
- **Scope:** não alterar default global do sandbox nem implementar UI/capability prompts específicos.
- **Architecture:** reutilizar `Sandbox/` existente; `CommandHookRunner` permanece dono do protocolo de hooks; endpoints/client não mudam.

## 9. Definition of Done

- [x] Todos os RFs implementados.
- [x] Todos os critérios de aceite cobertos por testes ou evidência equivalente.
- [x] Edge cases tratados.
- [x] `dotnet build` e testes focados passam; suíte ampla executada antes do PR.
- [x] Guardrails respeitados; logs sem PII/tokens.
- [x] Documentação EN/PT atualizada.
- [x] `python3 tools/check-spec-status.py` passa.

**Next action after DoD is complete:** abrir PR para `main`, acompanhar CI/review e, após merge, arquivar esta SPEC e a SPEC `hook-trust` conforme o fluxo do repositório.

## Open Questions / Pending Ambiguity

Nenhuma bloqueante. A fatia é intencionalmente ligada ao `Sandbox:Enabled` existente: isso evita mudar o comportamento de instalações que ainda não optaram pelo sandbox e reutiliza a configuração administrativa já documentada. O escape `lifecycle_hook` é global porque não existe ainda um modelo de capabilities por hook; capability prompts granulares ficam para evolução posterior.

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/905 (merged)
- Correções de análise estática/cobertura: https://github.com/afonsoft/OpenWebUiCode/pull/906 e https://github.com/afonsoft/OpenWebUiCode/pull/907 (merged)

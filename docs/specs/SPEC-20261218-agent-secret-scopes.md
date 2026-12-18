# SPEC-20261218-agent-secret-scopes

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `agent-secret-scopes` |
| Type | `Feature` + `API` |
| Stack | .NET 10 / ASP.NET Core Minimal APIs / Blazor WASM |
| Repository | `/home/ubuntu/repos/OpenWebUiCode` |
| Branch | `devin/1797560400-secret-scope-inventory` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sessão |
| Status | Done |

## 1. User Story

**As a** usuário/admin do OpenWebUiCode
**I want** controlar em quais superfícies de execução cada secret do agente pode ser injetado e inspecionar esse inventário sem expor valores
**So that** um token cadastrado para shell não fique automaticamente disponível em kernels Python, pipelines SCM ou terminais quando isso não for necessário.

**Problem context:** hoje `AgentSecretsEnvService` injeta todos os secrets globais∪usuário em toda superfície que monta processos (`shell_exec`, jobs, PTY, terminal local, `eval_kernel`, `scm_loop`, dev pipeline). Os valores são mascarados na saída, mas o processo ainda recebe o valor completo na env. Não há inventário de exposição nem escopo por secret. Esta é a primeira fatia do hardening P0.4 recomendado pela análise Claude/Devin; proxy por host, modo readonly e confirmação por uso ficam para fatias seguintes.

## 2. Scope

**In scope:**
- Metadados de escopo por secret, sem alterar valores nem exigir migração de banco.
- Superfícies internas `shell`, `terminal`, `eval` e `scm`.
- Resolução filtrada por superfície nos pontos de spawn existentes; scrub continua cobrindo todos os valores resolvidos, inclusive os não injetados.
- API user/admin aditiva para ler scopes e opcionalmente defini-los no upsert.
- Inventário mínimo em Settings mostrando scopes; campo avançado opcional por CSV no cadastro/upsert.
- Documentação EN/PT das limitações.
- Transparência de compatibilidade: secrets legados/sem scope explícito permanecem efetivamente em todos os escopos.

**Out of scope:**
- Proxy de credenciais, injeção por host, modo readonly ou broker fora do processo.
- Confirmação por uso e auditoria runtime de consumo por run/processo.
- Alterar comportamento do PAT gerenciado GitHub (`GITHUB_TOKEN`/`GH_TOKEN`/`GIT_ASKPASS`).
- Mudança automática de default para secrets existentes.
- Novas superfícies customizadas, UI complexa de checkboxes, workflow CI ou migrations EF.

## 3. Technical Context

- `src/OpenWebUI.Infrastructure/Services/UserSecretsService.cs` — store kv user/global e merge/override.
- `src/OpenWebUI.Infrastructure/Services/AgentSecretsEnvService.cs` — composição da env efetiva + scrub.
- `src/OpenWebUI.Application/Contracts/SecretsContracts.cs` — contratos da API.
- `src/OpenWebUI.Api/Endpoints/SecretEndpoints.cs` — endpoints user/admin.
- Pontos de consumo: `ShellExecBuiltinTool`, `ChatJobService`, `ToolInstallBuiltinTool`, `EvalKernelBuiltinTool`, `ScmLoopBuiltinTool`, `DevPipelineService`, `TerminalPtyEndpoints`, `LocalTerminalSpawner`.
- UI atual em `src/OpenWebUI.Client/Components/SettingsModal.razor` e métodos em `src/OpenWebUI.Client/Services/ApiService.cs`.
- Testes atuais: `tests/OpenWebUI.Api.Tests/UserSecretsTests.cs`, `CoverageRound2Tests.cs`, `BuiltinToolsTests.cs`.

**Files to create or modify:**
```text
.specs/SPEC-20261218-agent-secret-scopes.md
src/OpenWebUI.Infrastructure/Services/UserSecretsService.cs
src/OpenWebUI.Infrastructure/Services/AgentSecretsEnvService.cs
src/OpenWebUI.Application/Contracts/SecretsContracts.cs
src/OpenWebUI.Api/Endpoints/SecretEndpoints.cs
src/OpenWebUI.Api/Endpoints/TerminalPtyEndpoints.cs
src/OpenWebUI.Api/DevPipeline/DevPipelineService.cs
src/OpenWebUI.Infrastructure/Services/LocalTerminalSpawner.cs
src/OpenWebUI.Infrastructure/ChatTools/ChatJobService.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/ToolInstallBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/EvalKernelBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/ScmLoopBuiltinTool.cs
src/OpenWebUI.Client/Services/ApiService.cs
src/OpenWebUI.Client/Components/SettingsModal.razor
src/OpenWebUI.Client/wwwroot/i18n/*.json
tests/OpenWebUI.Api.Tests/UserSecretsTests.cs
tests/OpenWebUI.Api.Tests/CoverageRound2Tests.cs
tests/OpenWebUI.Api.Tests/EvalKernelTests.cs
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Modelo de escopo compatível

- **Description:** Todo secret pode ter uma lista opcional de scopes dentre `shell`, `terminal`, `eval`, `scm`.
- **Rules:** scopes são lowercase, únicos e validados; lista vazia é inválida; scope ausente/legado (`null`) significa todos os scopes para preservar compatibilidade; valores antigos continuam deserializando sem migration.
- **Input → Output:** JSON kv antigo sem scopes → scope efetivo `["shell","terminal","eval","scm"]`.

### RF-002: Resolução filtrada por superfície

- **Description:** `ResolveValuesAsync`/`AgentSecretsEnvService` filtram as variáveis injetadas pela superfície solicitada.
- **Rules:** `shell_exec`, jobs e `tool_install` usam `shell`; PTY/terminal local usam `terminal`; `eval_kernel` usa `eval`; `scm_loop` e dev pipeline usam `scm`; o scrub continua incluindo todos os valores resolvidos, mesmo quando não injetados; PAT gerenciado GitHub segue o comportamento atual. Como o kernel Python é persistente, mudança no ambiente efetivo de secrets reinicia o kernel em vez de reter um secret removido/alterado.
- **Input → Output:** secret com scope `eval` → presente no kernel Python, ausente de shell, mas ainda mascarado em saídas.

### RF-003: API aditiva de scopes

- **Description:** listagens user/admin expõem scopes efetivos; PUT aceita `scopes` opcional.
- **Rules:** omitir `scopes` preserva o scope existente ao atualizar e usa o default compatível (todos) ao criar; enviar scopes válidos substitui o conjunto; scope desconhecido/duplicado/vazio retorna 400; valores nunca aparecem na resposta; isolamento user/admin existente permanece.
- **Input → Output:** `PUT /api/v1/secrets/TOKEN {"value":"x","scopes":["eval"]}` → listagem mostra `scopes:["eval"]` e nunca `x`.

### RF-004: Inventário mínimo em Settings

- **Description:** Settings mostra scopes efetivos de cada secret e permite informar scopes opcionalmente em formato CSV no cadastro/upsert.
- **Rules:** campo vazio omite `scopes` (preservando existente/default); CSV é normalizado sem espaços; UI usa i18n nos 8 locales e não reexibe valores; classes existentes são reutilizadas.
- **Input → Output:** usuário cadastra `TOKEN` com `eval` → lista mostra `eval`; cadastro sem scopes → lista mostra todos.

### RF-005: Documentação operacional

- **Description:** documentar scopes, superfícies e limitações em inglês e português.
- **Rules:** afirmar explicitamente que scopes reduzem exposição por superfície mas não impedem exfiltração por um processo que recebeu o secret; host/proxy/readonly/confirmação por uso ficam fora desta v1; PAT gerenciado permanece no comportamento anterior.

**Business rules / invariants:**
- Nenhum endpoint/log/evento novo pode expor valores.
- Mudança de scope vale na próxima resolução/spawn, sem restart.
- Scrub nunca pode ficar mais fraco por causa da filtragem.
- Feature é backward-compatible para secrets legados e clients antigos.

## 5. API Contract

**GET `/api/v1/secrets`** — autenticado.

```json
[
  {
    "name": "SONAR_TOKEN",
    "source": "user",
    "createdAt": 1766000000,
    "updatedAt": 1766000000,
    "scopes": ["shell", "terminal", "eval", "scm"]
  }
]
```

**PUT `/api/v1/secrets/{name}`** — autenticado.

```json
{ "value": "write-only", "scopes": ["shell"] }
```

**GET/PUT/DELETE `/api/v1/configs/secrets[/{name}]`** — admin, mesmo shape de listagem/upsert.

Erros esperados: 400 validação; 401 sem autenticação; 403 não admin no nível global.

## 6. Acceptance Criteria

- [ ] **Given** um secret legado sem metadata, **when** listado/resolvido, **then** aparece/comporta-se como todos os scopes.
- [ ] **Given** um secret user com `scopes:["eval"]`, **when** shell e eval resolvem env, **then** shell não recebe a variável, eval recebe e o valor continua no scrub em ambos.
- [ ] **Given** um secret global com `scopes:["terminal"]`, **when** a PTY e shell resolvem, **then** apenas a superfície terminal recebe a variável.
- [ ] **Given** `scopes` omitido em update, **when** o valor é alterado, **then** o conjunto anterior é preservado.
- [ ] **Given** scope desconhecido, duplicado ou lista vazia, **when** PUT é chamado, **then** retorna 400 sem gravar.
- [ ] **Given** override user→global, **when** os scopes diferem, **then** o scope do nível vencedor (user) governa o valor efetivo.
- [ ] **Given** a listagem da API/UI, **when** scopes são exibidos, **then** nenhum valor aparece.
- [ ] **Given** um secret usado em subprocesso, **when** o output ecoa o valor mesmo fora da superfície permitida, **then** o scrub continua mascarando.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| JSON antigo | `{"value":"x","createdAt":1,"updatedAt":1}` | scope efetivo todos |
| Case/espaços | `[" Shell ", "shell"]` | normalização/duplicidade validada de forma determinística |
| Update por client antigo | somente `value` | preserva scope anterior |
| Secret removido | delete user | override some e scope/valor global voltam a valer |
| Nenhum scope efetivo na superfície | scope `eval` em shell | variável ausente; processo continua funcionando |

## 7. Task Plan (agent execution)

- [x] **T1 — Red store/API:** testes falhando de serialização legada, validação, preservação e resposta de scopes.
- [x] **T2 — Green store/API:** modelo, validação, contratos e endpoints.
- [x] **T3 — Red env:** testes falhando de filtragem por superfície e scrub total.
- [x] **T4 — Green env:** filtragem e wiring dos consumidores.
- [x] **T5 — UI/i18n/docs:** inventário/campo CSV, locales e documentação EN/PT.
- [x] **T6 — Validação/PR:** build, testes focados, guards, CI/review.

**7.1 Validation strategy**

| Type / Stack | Required evidence |
|---|---|
| **.NET** | Unit/integration tests dos requisitos; build Release limpo; focused suite verde; full suite/coverage via CI. |
| **Frontend** | Drift guards CSS/a11y/i18n; nenhum novo valor secret exposto. |
| **Security** | Responses/documentação sem valores; teste de scrub para secret fora da superfície. |

## 8. Organization Guardrails

- Nunca commit direto em `main`; usar a branch do metadata.
- Não modificar `.github/workflows/`.
- Não commitar secrets reais; testes usam sentinelas fictícias.
- Não usar suppressions nem reduzir gates.
- Mudança de UI `.razor` exige drift guards; `tailwind.css` só se novas classes forem introduzidas.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Acceptance criteria cobertos por testes passando.
- [x] Edge cases tratados.
- [x] Build/testes focados verdes e guards limpos.
- [x] Documentação EN/PT atualizada.
- [x] Nenhum valor secret em API, logs, testes ou docs.
- [x] PR aberto e CI/review acompanhados.

## Open Questions / Pending Ambiguity

- Defaults mais restritivos para novos secrets e escopo/proxy do PAT gerenciado serão decididos na próxima fatia, depois do inventário/scope compatível.

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/909 (merged)
- CI pós-merge na `main` verificado verde.

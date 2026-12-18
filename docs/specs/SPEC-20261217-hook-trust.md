# SPEC-20261217-hook-trust

## 0. Metadata

| Field | Value |
|-------|-------|
| Feature | `hook-trust` |
| Type | Feature / Security |
| Stack | .NET 10 / ASP.NET Core / Blazor WASM |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797541797-hooks-trust` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sessão |
| Status | Done |

## 1. User Story

**As a** administrador ou usuário dono de um workspace OpenWebUiCode  
**I want** hooks vindos de repositório/workspace só executem depois de aprovação explícita por conteúdo  
**So that** um repositório não confiável não consiga persistir execução automática de comandos ou prompts no servidor apenas porque foi vinculado/clonado.

**Problem context:**
A SPEC original de lifecycle hooks documentava que hooks `command` rodam com o usuário do servidor. A primeira fatia de hardening removeu secrets herdados do ambiente, mas hooks declarados em `.openwebui`, `.devin` ou `.claude` dentro de um repositório ainda executam implicitamente em toda run. Isso cria persistência de execução automática: um repo público malicioso, um pull malicioso ou até conteúdo escrito por uma run anterior em scratch pode instalar hooks que passam a rodar sem nova aprovação. Além disso, `POST /hooks/test` permite dry-run de comando arbitrário a qualquer usuário autenticado.

Esta SPEC é a segunda fatia da Wave 0 de hardening. Ela implementa trust por usuário + escopo + hash do hook. Sandbox de processo, prompt-injection probe, escopo/proxy de secrets e OTel ficam para fatias seguintes.

## 2. Scope

**In scope:**

- Trust explícito para hooks carregados de arquivos dentro do workdir/repo/scratch.
- Hash estável por conteúdo semântico do hook (`event`, `matcher`, `type`, `command`, `timeout`).
- Escopo de trust por repositório (`owner/repo`) quando houver binding; fallback por path absoluto do workdir para scratch/workspace sem binding.
- Persistência por usuário no `ConfigService` kv; sem migration.
- Hooks do arquivo do usuário `~/.config/openwebui/hooks.json` continuam implicitamente confiáveis.
- Hooks não confiáveis são ignorados (fail closed) e auditados como `untrusted`, sem bloquear a run.
- Endpoint para listar trust status e aprovar/revogar hashes dos hooks atualmente resolvidos.
- `PUT /hooks` admin passa a aprovar automaticamente os hooks do arquivo nativo gravado por aquela rota, pois a escrita admin já é uma aprovação explícita.
- `POST /hooks/test` passa a exigir admin.
- Documentação operacional EN/PT.

**Out of scope:**

- Sandbox/namespace/chroot/bubblewrap dos hooks.
- UI nova de administração de lifecycle hooks.
- Trust organization-wide ou compartilhado entre usuários.
- Scan determinístico do conteúdo dos hooks (plugins/skills já têm scan próprio).
- Prompt-injection probe probabilístico/LLM.
- Proxy de credenciais ou mudança no modelo de secrets.
- Mudanças em `.github/workflows/`.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/ChatTools/LifecycleHookService.cs` — enforcement fail-closed antes de executar hooks.
- Novo `src/OpenWebUI.Infrastructure/ChatTools/HookTrustService.cs` — hash, escopo e kv por usuário.
- `src/OpenWebUI.Api/Endpoints/HookEndpoints.cs` — status/approve/revoke e admin no dry-run.
- `src/OpenWebUI.Api/Program.cs` — DI do trust service.
- Testes em `tests/OpenWebUI.Api.Tests/`.

**Files to read before implementing:**

- `CLAUDE.md`, `.claude/rules/`
- `docs/specs/SPEC-20261031-lifecycle-hooks.md`
- `.specs/SPEC-20261217-agent-boundary-hardening.md`
- `src/OpenWebUI.Infrastructure/ChatTools/HookDefinition.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/HookConfigLoader.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/LifecycleHookService.cs`
- `src/OpenWebUI.Infrastructure/Services/WorkspaceRepoService.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolApprovalOverrideService.cs`
- `src/OpenWebUI.Api/Endpoints/HookEndpoints.cs`
- `tests/OpenWebUI.Api.Tests/LifecycleHookTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261217-hook-trust.md
src/OpenWebUI.Infrastructure/ChatTools/HookTrustService.cs      (novo)
src/OpenWebUI.Infrastructure/ChatTools/LifecycleHookService.cs
src/OpenWebUI.Api/Endpoints/HookEndpoints.cs
src/OpenWebUI.Api/Program.cs
tests/OpenWebUI.Api.Tests/LifecycleHookTests.cs
tests/OpenWebUI.Api.Tests/HookTrustTests.cs                     (novo ou equivalente)
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Hash estável do hook

- **Description:** Todo hook resolvido possui hash SHA-256 determinístico do conteúdo semântico.
- **Rules:** hash inclui `event`, `matcher` ou ausência, `type`, `command` e `timeout` normalizados/ordinais; não inclui path da origem nem quebras de formatação do arquivo JSON; algoritmo é estável entre processos.
- **Input → Output:** dois hooks semanticamente iguais em fontes diferentes → mesmo hash; mudança de um caractere no command → hash diferente.

### RF-002: Trust por usuário, escopo e hash

- **Description:** Hooks de workdir/repo/scratch só executam quando o hash estiver aprovado para o usuário e escopo atuais.
- **Rules:** escopo é `repo:{owner/repo}` lowercase quando `WorkspaceRepoService` resolve binding efetivo; fallback `path:{fullpath}` quando não há binding; grants ficam em `user:{userId}:hook-trust` no kv; aprovação de um usuário nunca vale para outro.
- **Input → Output:** hook aprovado para `repo:a/b` executa em worktrees daquele repo para o mesmo usuário; o mesmo hook em `repo:c/d` ou outro usuário não executa.

### RF-003: Fail closed sem derrubar a run

- **Description:** Hook não confiável é ignorado e auditado.
- **Rules:** nenhum processo/LLM de hook não confiável é iniciado; auditoria de run registra decisão `untrusted` com evento, origem, tipo e hash; a run segue como se o hook não existisse; erro na consulta de trust também falha fechado para aquele hook.
- **Input → Output:** repo contém hook `PreToolUse` não aprovado → tool executa pelo gate normal, sem efeito do hook, e evento `hook.decision` marca `untrusted`.

### RF-004: Hooks da conta do servidor confiáveis

- **Description:** Hooks carregados exclusivamente de `~/.config/openwebui/hooks.json` da conta do servidor não exigem grant, mas não são expostos no `GET` para usuários não admin porque podem conter paths/endpoints/segredos do operador.
- **Rules:** a comparação é por path completo da origem; qualquer arquivo dentro do workdir/repo/scratch exige trust, inclusive `.openwebui/hooks.json` gravado por uma run anterior.
- **Input → Output:** mesmo command no arquivo do usuário executa; no repo só executa após approve.

### RF-005: API de trust

- **Description:** `GET /api/v1/workspace/repo/hooks` informa `trustHash`, `trusted`, `trustScope` e `userConfig`; endpoints permitem aprovar/revogar hashes.
- **Rules:** `POST /hooks/trust` aceita `{ "hashes": [...] }` e só aprova hashes atualmente resolvidos no escopo do usuário/chat; `DELETE /hooks/trust/{hash}` revoga mesmo quando o hook já não está mais presente; respostas não persistem nem expõem mais conteúdo que o GET já expõe hoje; usuário autenticado só aprova para o próprio escopo.
- **Input → Output:** hash desconhecido → 400/404 sem alterar grants; hash válido → `trusted=true` no GET seguinte.

### RF-006: Escrita admin e dry-run seguro

- **Description:** Fluxos administrativos existentes não contornam o modelo.
- **Rules:** `PUT /hooks` continua admin-only e aprova automaticamente os hooks do arquivo nativo que acabou de ser gravado; `POST /hooks/test` passa a ser admin-only; nenhum endpoint executa hook de repo não confiável fora do dry-run explícito.
- **Input → Output:** usuário não admin chamando `/hooks/test` → 403; admin gravando hook nativo → hook fica trusted sem segundo POST.

### RF-007: Documentação operacional curta

- **Description:** Documentar trust em inglês e português.
- **Rules:** explicar approve/revoke, invalidação automática por mudança de hash e que sandbox ainda não existe; manter aviso de que hooks rodam com o usuário do servidor.

**Business rules / invariants:**

- Nenhum secret ou valor sensível pode aparecer em logs, testes ou auditoria; auditoria usa hash/origem, não stdout arbitrário além do comportamento já existente.
- Trust nunca é herdado entre usuários.
- Falha de trust/hook não pode quebrar enqueue ou finalização da run.
- Hooks da conta do servidor continuam funcionando sem migração e sem exposição de conteúdo para não admins.

## 5. API Contract

**GET `/api/v1/workspace/repo/hooks?chatId=`** — autenticado.

Response item:

```json
{
  "event": "PreToolUse",
  "matcher": "shell_exec",
  "type": "command",
  "command": "./guard.sh",
  "timeoutSeconds": 60,
  "source": "/path/.openwebui/hooks.json",
  "trustHash": "sha256hex",
  "trusted": false,
  "trustScope": "repo:owner/repo",
  "userConfig": false
}
```

**POST `/api/v1/workspace/repo/hooks/trust?chatId=`** — autenticado.

```json
{ "hashes": ["sha256hex"] }
```

Response: `{ "scope": "repo:owner/repo", "approved": 1, "trusted": ["sha256hex"] }`.

**DELETE `/api/v1/workspace/repo/hooks/trust/{hash}?chatId=`** — autenticado. Response: `{ "scope": "...", "revoked": true }`.

Erros: 401 sem auth; 400 hash inválido/ausente; 404 hash não pertence aos hooks atualmente resolvidos na aprovação, ou não possui grant na revogação.

## 6. Acceptance Criteria

- [x] **Given** um hook `command` em `.openwebui/hooks.json` do repo sem grant, **when** uma run dispara o evento, **then** o comando não executa e a auditoria registra `untrusted`.
- [x] **Given** o mesmo hook, **when** o usuário aprova seu hash via API, **then** a próxima run executa o hook.
- [x] **Given** um hook aprovado, **when** seu `command` muda no arquivo, **then** o hash muda e ele volta a não executar.
- [x] **Given** o mesmo hook em outro repo/usuário, **when** não há grant nesse escopo, **then** ele não executa.
- [x] **Given** hook em `~/.config/openwebui/hooks.json` da conta do servidor, **when** a run dispara, **then** ele executa sem grant.
- [x] **Given** `PUT /hooks` admin, **when** grava `.openwebui/hooks.json`, **then** os hooks desse arquivo ficam aprovados automaticamente.
- [x] **Given** usuário não admin, **when** chama `POST /hooks/test`, **then** recebe 403.
- [x] **Given** erro indisponibilizando o kv de trust, **when** um hook repo seria executado, **then** ele é pulado sem derrubar a run.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Hook sem matcher | `matcher=null` | hash inclui marcador de ausência; aprovação normal |
| Hooks idênticos em fontes repo diferentes | mesmo event/type/command/timeout | mesmo hash; trust vale por escopo, não por arquivo |
| Scratch sem binding | sem repo vinculado | scope `path:{fullpath}`; recriação da mesma pasta preserva grant |
| Worktree isolado por run | repo aprovado | hash continua válido porque scope é repo, não path do worktree |
| Hash inválido na API | string vazia/não hex | 400 sem alteração |
| Hook user + repo juntos | origens mistas | user executa; repo exige grant |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** confirmar contratos atuais e pontos de execução/listagem.
- [x] **T2 — Trust red:** escrever testes falhando de hash/escopo/skip/user-config/revogação.
- [x] **T3 — Trust green:** implementar `HookTrustService` + enforcement no `LifecycleHookService`.
- [x] **T4 — API red/green:** testar e implementar status/approve/revoke, auto-trust no PUT admin e 403 no dry-run não admin.
- [x] **T5 — Docs/validação:** documentação EN/PT, testes focados, build e suíte ampla.
- [x] **T6 — Done + PR:** abrir PR e acompanhar CI/review.

**7.1 Validation strategy**

| Type / Stack | Required evidence |
|---|---|
| **.NET** | Unit tests de hash/trust/enforcement; integration tests de endpoints; `dotnet build` sem warnings novos; testes focados verdes; suíte ampla antes do PR. |
| **Security** | Teste prova que hook repo não executa antes de approve; mudança de conteúdo invalida; usuário/escopo isolados; scan de secrets no diff limpo. |

## 8. Organization Guardrails

- **Branches:** nunca commit direto em `main`; usar `devin/1797541797-hooks-trust`.
- **Workflows:** não modificar `.github/workflows/`.
- **Security:** não commitar secrets; não logar comandos/stdout com dados potencialmente sensíveis além do comportamento já existente; dry-run admin-only.
- **Scope:** não implementar sandbox, prompt-injection probe, secrets proxy, OTel ou UI nesta SPEC.
- **Architecture:** enforcement em Infrastructure; endpoints finos; nenhuma lógica no Client.

## 9. Definition of Done

- [x] Todos os RFs implementados.
- [x] Todos os critérios de aceite cobertos por testes ou evidência equivalente.
- [x] Edge cases tratados.
- [x] `dotnet build` e testes focados passam; suíte ampla executada antes do PR.
- [x] Guardrails respeitados; logs sem PII/tokens.
- [x] Documentação EN/PT atualizada.
- [x] `python3 tools/check-spec-status.py` passa.

**Next action after DoD is complete:** abrir PR para `main`, acompanhar CI/review e, após merge, arquivar a SPEC conforme o fluxo do repositório.

## Open Questions / Pending Ambiguity

Nenhuma bloqueante. O usuário aprovou a implementação das recomendações na mensagem “Aprovado, pode implementar”; esta SPEC registra a próxima fatia security-first da Wave 0. A aprovação é por usuário porque o risco principal é conteúdo de repositório executar sem consentimento; o modelo não tenta resolver ainda a separação de privilégios do processo servidor, que depende da fatia de sandbox.

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/904 (merged)

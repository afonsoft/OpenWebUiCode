# SPEC-20261218-command-pack-engineering

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `command-pack-engineering` |
| Type | Feature / Agent harness / Slash commands |
| Stack | .NET 10 / ASP.NET Core / Blazor WASM |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797584056-command-pack-engineering` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sessão |
| Status | Done |

## 1. User Story

**As a** usuário do chat agente
**I want** comandos slash embutidos para fluxos comuns de engenharia (`/verify`, `/review`, `/security-review`, `/deep-research`, `/doctor`, `/init`)
**So that** eu consiga invocar práticas boas de validação, revisão, pesquisa e diagnóstico sem memorizar prompts longos nem depender de cada repositório já trazer seus próprios commands.

**Problem context:**
A análise Claude/Devin aprovada identificou que o OpenWebUiCode já tem as tools subjacentes (shell, web search/fetch, diff, GitHub, leitura/escrita, permissions), mas não empacota fluxos de engenharia como commands first-class. A fatia `slash-control-plane` entregou inspeção read-only; esta fatia entrega comandos de prompt versionados no servidor, usando o pipeline de commands markdown já existente.

## 2. Scope

**In scope:**

- Catálogo server-side embutido de 6 commands:
  - `/verify` — validação evidence-first do alvo ou diff atual.
  - `/review` — revisão read-only de diff/alvo com achados verificados.
  - `/security-review` — revisão read-only focada em vulnerabilidades concretas.
  - `/deep-research` — pesquisa web multi-fonte com citações.
  - `/doctor` — diagnóstico read-only do setup do agente/workspace.
  - `/init` — inicialização/melhoria assistida de instruções AGENTS/CLAUDE/rules.
- Templates markdown com frontmatter, interpolação `$ARGUMENTS`/posicionais pelo pipeline existente.
- Commands embutidos disponíveis mesmo sem repositório vinculado, usando o workdir scratch quando aplicável.
- Precedência: command de projeto/global com o mesmo nome substitui o embutido.
- i18n das descrições exibidas no composer e inclusão desses commands no `/help` quando carregados.
- Documentação EN/PT e testes de descoberta, expansão, endpoint e client.

**Out of scope:**

- Executar comandos diretamente no client ou criar um pipeline hardcoded multiagente.
- `/ship`, `/steward`, `/batch`, `/eval-builder`, `/simplify`, `/skill-doctor`, `/fewer-permission-prompts`.
- Shell expansion `!` nos templates embutidos.
- Mudanças em workflows `.github/workflows/`, permissões/branch protection, schema/migrations.
- Autoescrita destrutiva por `/init`: arquivos existentes exigem proposta/confirmation do agente antes de overwrite.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Services/SkillDiscoveryService.cs` — merge do catálogo embutido com commands project/global.
- Novo catálogo estático server-side em `src/OpenWebUI.Infrastructure/Services/EngineeringCommandPack.cs`.
- `src/OpenWebUI.Api/Endpoints/RepoSkillEndpoints.cs` — commands disponíveis sem repo vinculado; skills continuam exigindo binding.
- `src/OpenWebUI.Client/Services/RepoSlashCommands.cs` e `ChatView.razor` — badge/fonte/i18n e help.
- `src/OpenWebUI.Client/wwwroot/i18n/*.json` — descrições dos commands.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md`.

**Files to read before implementing:**

- `.specs/SPEC-20261218-slash-control-plane.md`
- `src/OpenWebUI.Infrastructure/Services/SkillDiscoveryService.cs`
- `src/OpenWebUI.Infrastructure/Services/RepoCommandService.cs`
- `src/OpenWebUI.Api/Endpoints/RepoSkillEndpoints.cs`
- `src/OpenWebUI.Api/Endpoints/ChatRunEndpoints.cs`
- `src/OpenWebUI.Client/Services/RepoSlashCommands.cs`
- `src/OpenWebUI.Client/Components/ChatView.razor`
- `tests/OpenWebUI.Api.Tests/SkillDiscoveryTests.cs`
- `tests/OpenWebUI.Api.Tests/RepoSkillEndpointsTests.cs`
- `tests/OpenWebUI.Api.Tests/RepoCommandServiceTests.cs`
- `tests/OpenWebUI.Client.Tests/RepoSlashCommandsTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261218-command-pack-engineering.md
src/OpenWebUI.Infrastructure/Services/EngineeringCommandPack.cs (novo)
src/OpenWebUI.Infrastructure/Services/SkillDiscoveryService.cs
src/OpenWebUI.Api/Endpoints/RepoSkillEndpoints.cs
src/OpenWebUI.Client/Services/RepoSlashCommands.cs
src/OpenWebUI.Client/Components/ChatView.razor
src/OpenWebUI.Client/wwwroot/i18n/{en-US,pt-BR,es-ES,fr-FR,de-DE,it-IT,ja-JP,zh-CN}.json
tests/OpenWebUI.Api.Tests/SkillDiscoveryTests.cs
tests/OpenWebUI.Api.Tests/RepoSkillEndpointsTests.cs
tests/OpenWebUI.Api.Tests/RepoCommandServiceTests.cs
tests/OpenWebUI.Client.Tests/RepoSlashCommandsTests.cs
tests/OpenWebUI.Client.Tests/ChatSlashControlTests.cs (se /help for alterado)
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Catálogo embutido versionado no servidor

- **Description:** os 6 commands devem ser `RepoEntry` embutidos no backend, com corpo markdown, descrição-chave i18n, escopo `builtin` e modo explícito quando necessário.
- **Rules:** nenhum template usa shell expansion; templates são curtos para minimizar tokens; paths usam prefixo `builtin:commands/`; nomes são lowercase estáveis.
- **Input → Output:** scan vazio → catálogo contém os 6 commands com scope `builtin`.

### RF-002: Precedência e descoberta

- **Description:** commands embutidos são defaults de menor precedência que project/global.
- **Rules:** command de projeto ou global com mesmo nome substitui o embutido; nomes distintos convivem; cache/invalidação continuam funcionando; cap de descoberta não duplica entradas.
- **Input → Output:** `.claude/commands/review.md` customizado → expansão usa o corpo customizado, não o embutido.

### RF-003: Disponibilidade sem repositório vinculado

- **Description:** endpoints de list/detail/expand de commands devem expor os embutidos mesmo sem repo binding.
- **Rules:** autenticação e ownership de chat continuam obrigatórios; skills continuam 404 sem binding; workdir efetivo sem repo é o scratch já existente; commands de projeto simplesmente não existem nesse caso.
- **Input → Output:** usuário autenticado sem repo → `GET /commands` retorna os 6 embutidos; `/deep-research` expande.

### RF-004: Templates/modos seguros

- **Description:** os templates orientam o agente sem executar nada localmente no client nem hardcodar credenciais/caminhos.
- **Rules:**
  - `/verify`: mode `build`; valida o alvo/diff com evidence-first, escolhe comandos estreitos e reporta o que não foi verificado; não corrige salvo pedido explícito.
  - `/review`: mode `plan`; não modifica arquivos; verifica achados antes de reportar, com severidade/file:line/evidência.
  - `/security-review`: mode `plan`; foco em authz/authn, injection, secrets, crypto, deserialization, dependency/workflow/trust boundary; só achados concretos/acionáveis.
  - `/deep-research`: mode `plan`; usa fontes atuais/oficiais quando possível, cruza fontes e cita URLs sem inventar citação.
  - `/doctor`: mode `plan`; diagnóstico read-only de setup/instruções/validação/hooks/permissions com achados e correções propostas.
  - `/init`: mode `build`; cria/melhora instruções concisas, mas nunca sobrescreve conteúdo existente sem confirmação.
- **Input → Output:** expand endpoint retorna prompt interpolado + mode esperado.

### RF-005: UX/i18n/help

- **Description:** as descrições dos commands embutidos devem aparecer localizadas no autocomplete e esses commands devem poder aparecer no `/help` quando presentes no catálogo carregado.
- **Rules:** chaves `chat.cmd_pack_*` nos 8 locales; commands customizados continuam exibindo sua descrição textual; badge/fonte diferencia command embutido sem quebrar a expansão pelo endpoint `/commands/{name}/expand`.
- **Input → Output:** prefixo `/ver` → `/verify` com descrição localizada; `/help` inclui `/verify` quando o catálogo está carregado.

### RF-006: Documentação e testes

- **Description:** documentar comportamento, precedência, disponibilidade sem repo e limites read-only/mutáveis.
- **Rules:** docs EN/PT; testes red→green para scan/override/endpoints/expansion/client; guards i18n/CSS/a11y/SPEC passam; nenhum secret ou credencial nos templates.

**Business rules / invariants:**

- Commands embutidos são prompts/versioned templates, não execução hardcoded.
- Nenhum template executa shell expansion nem contém secrets.
- Project/global pode substituir defaults por nome.
- `/review`, `/security-review`, `/deep-research` e `/doctor` são read-only por modo/prompt; `/init` é o único que pode escrever, com confirmação para overwrite.

## 5. API Contract

Nenhum endpoint novo.

Comportamento alterado dos endpoints existentes autenticados:

**GET `/api/v1/workspace/repo/commands`**

- Sem repo vinculado: antes 404 `{bound:false}`; agora retorna commands embutidos/globais disponíveis. Skills continuam 404 sem binding.
- Item embutido:

```json
{
  "name": "verify",
  "description": "chat.cmd_pack_verify",
  "agent": null,
  "model": null,
  "subtask": false,
  "source": "command",
  "path": "builtin:commands/verify.md",
  "scope": "builtin"
}
```

**POST `/api/v1/workspace/repo/commands/{name}/expand`**

```json
{
  "prompt": "Verify ...",
  "agent": null,
  "model": null,
  "mode": "build",
  "subagent": false
}
```

Erros permanecem: 401 sem auth; 404 command inexistente/chat inexistente; 400 para frontmatter inválido de command customizado.

## 6. Acceptance Criteria

- [x] **Given** scan de workdir vazio, **when** `SkillDiscoveryService.Scan` executa, **then** os 6 commands embutidos existem com scope `builtin`.
- [x] **Given** command custom `review` no projeto, **when** scan/expand executa, **then** o corpo customizado vence o embutido.
- [x] **Given** usuário autenticado sem repo, **when** GET `/commands`, **then** recebe os embutidos; GET `/skills` continua 404 `bound:false`.
- [x] **Given** `/verify abc` expansion, **when** POST expand executa, **then** o prompt contém `abc` e `mode=build`.
- [x] **Given** `/review` expansion, **when** POST expand executa, **then** o prompt instrui não modificar arquivos e `mode=plan`.
- [x] **Given** `/security-review` expansion, **when** POST expand executa, **then** cobre authz/injection/secrets/trust boundaries e `mode=plan`.
- [x] **Given** `/deep-research` expansion, **when** POST expand executa, **then** exige fontes/citações e `mode=plan`.
- [x] **Given** `/init` expansion, **when** POST expand executa, **then** proíbe overwrite sem confirmação e `mode=build`.
- [x] **Given** autocomplete `/ver`, **when** catálogo carregado, **then** `/verify` aparece com descrição localizada e expande pelo endpoint existente.
- [x] **Given** `/help`, **when** catálogo carregado, **then** os commands embutidos aparecem sem criar mensagem/run.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Args vazios | `/verify` | template orienta inferir/validar o diff ou workspace atual |
| Override por repo | `.claude/commands/verify.md` | project command vence builtin |
| Sem repo | `/deep-research pergunta` | expansão funciona usando scratch/sem project commands |
| Command inexistente | `/nope` | 404/fluxo atual inalterado |
| Templates | qualquer args | `$ARGUMENTS` interpolado uma vez; nenhum shell block executado |

## 7. Task Plan (agent execution)

- [x] **T1 — Red discovery/endpoints:** testes falhando de scan vazio, override, endpoints sem repo e expansão/modos.
- [x] **T2 — Green command pack:** implementar catálogo embutido, merge/precedência e disponibilidade sem repo.
- [x] **T3 — Red UX/i18n/help:** testes falhando de badge/descrição localizada e help.
- [x] **T4 — Green UX/i18n/help:** client merge/render/help, chaves nos 8 locales.
- [x] **T5 — Docs/validação/PR:** docs EN/PT, guards, build/testes, PR, CI/review/pós-merge.

**7.1 Validation strategy**

| Type / Stack | Required evidence |
|---|---|
| **API/.NET** | Unit/integration tests de discovery/endpoints/expansion; build Release limpo. |
| **Client** | Tests do merge/help/i18n behavior; autocomplete continua expandindo via endpoint. |
| **Segurança** | Templates sem secrets/shell expansion; endpoints sem repo não vazam project content. |
| **Docs/i18n** | EN/PT atualizados; paridade de chaves nos 8 locales. |

## 8. Organization Guardrails

- Nunca commit direto em `main`; usar a branch do metadata.
- Não modificar `.github/workflows/` nesta fatia.
- Não commitar secrets, `.env`, `webui.db` ou bases SQLite.
- Manter TDD red→green e documentação XML em APIs públicas.


## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/914 (merged)
- Follow-up de segurança exigido pelo edge case de shell expansion: https://github.com/afonsoft/OpenWebUiCode/pull/915 (merged)
- CI pós-merge na `main` verificado verde no commit `2d2f30e5`.

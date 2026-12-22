# SPEC-20261222-secrets-vault-server-only-scope

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `secrets-vault-server-only-scope` |
| Type | `Feature` |
| Stack | `.NET 10, ASP.NET Core Minimal APIs, EF Core/SQLite` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/devin-20261222-secrets-vault-server-only` |
| Ticket | N/A |
| Status | `Done` |

## 1. User Story

**As a** administrador do OpenWebUiCode
**I want** que credenciais usadas apenas por servidores/conectores (Slack, Teams, Telegram, webhooks e integrações futuras) sejam resolvidas exclusivamente no processo servidor autorizado
**So that** um usuário com acesso a shell/terminal/eval do agente não consiga transformar o vault em um exfiltration oracle para credenciais de bots e integrações.

**Problem context:**
O vault já é criptografado em repouso e possui escopos `shell`, `terminal`, `eval` e `scm`. Entretanto, segredos gravados sem escopo explícito são efetivamente válidos para todos esses escopos (`UserSecretsService.EffectiveScopes`). Os fluxos de gateway persistem segredos de bot/verificação por meio do overload sem escopos em `GatewayEndpoints`, enquanto `AgentSecretsEnvService` injeta no ambiente de processos do agente qualquer segredo permitido para o surface. Além disso, `AutomationHook.Secret` representa signing secrets de webhooks de automação fora desse modelo server-only consolidado. Isso foi identificado como decisão arquitetural a corrigir, não como bug isolado de um adapter.

## 2. Scope

**In scope:**
- Criar um escopo/semântica `server` (ou equivalente) para segredos resolvíveis somente por serviços servidor-side autorizados.
- Criar uma camada broker/resolver server-only com allowlist de consumidores e auditoria de acesso.
- Migrar os segredos conhecidos de gateway (`SecretRef` e `VerificationSecretRef`) e os signing secrets de automation hooks (`AutomationHook.Secret`) para o modo server-only sem exigir reconfiguração manual.
- Garantir que `shell`, `terminal`, `eval` e `scm` nunca recebam segredos server-only, mesmo quando o chamador conhece o nome da chave.
- Manter funcionais Slack, Teams e Telegram após a migração.
- Documentar o modelo em pt-BR e en-US.

**Out of scope:**
- KMS, HSM, Vault corporativo ou rotation automática com provedor externo.
- Redesenho completo do vault ou remoção dos escopos atuais.
- Exposição de segredos server-only em UI, API, logs, artifacts ou payload de modelo.
- Alteração de `.github/workflows/`.
- Sandboxing/outposts/remote execution.

## 3. Technical Context

**Where the change happens** (architecture, layers, integrations):
- `Domain`: possível extensão de metadados/escopo dos segredos armazenados.
- `Infrastructure`: `UserSecretsService`, `AgentSecretsEnvService`, resolução server-side e migration/backfill.
- `Api`: endpoints de gateway, automation hooks e qualquer endpoint de secrets que precise impedir escopo inválido.
- `Gateway`: adapters/runner devem resolver credenciais no servidor, sem passar pelo ambiente de processos controláveis pelo agente.
- `Client`: apenas se a UI de secrets precisar representar o novo escopo.

**Files to read before implementing:**
- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `src/OpenWebUI.Infrastructure/Services/UserSecretsService.cs`
- `src/OpenWebUI.Infrastructure/Services/AgentSecretsEnvService.cs`
- `src/OpenWebUI.Api/Endpoints/GatewayEndpoints.cs`
- `src/OpenWebUI.Api/Endpoints/SecretEndpoints.cs`
- `src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/GatewayInboundService.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/SlackAdapter.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/TeamsAdapter.cs`
- `src/OpenWebUI.Infrastructure/Services/Gateway/TelegramAdapter.cs`
- `docs/specs/SPEC-20261220-secrets-vault-hardening.md`
- `docs/specs/SPEC-20261221-teams-gateway.md`

**Files to create or modify:**
```text
src/OpenWebUI.Domain/Entities.cs
src/OpenWebUI.Application/Contracts/SecretsContracts.cs
src/OpenWebUI.Infrastructure/Data/AppDbContext.cs
src/OpenWebUI.Infrastructure/Migrations/*ServerOnlySecrets*.cs
src/OpenWebUI.Infrastructure/Services/UserSecretsService.cs
src/OpenWebUI.Infrastructure/Services/AgentSecretsEnvService.cs
src/OpenWebUI.Infrastructure/Services/ServerSecretResolver.cs (novo, se necessário)
src/OpenWebUI.Infrastructure/Services/Gateway/*.cs
src/OpenWebUI.Api/Endpoints/GatewayEndpoints.cs
src/OpenWebUI.Api/Endpoints/SecretEndpoints.cs
src/OpenWebUI.Api/Endpoints/AutomationHookEndpoints.cs
tests/OpenWebUI.Api.Tests/UserSecretsServiceTests.cs
tests/OpenWebUI.Api.Tests/GatewayEndpointsTests.cs
tests/OpenWebUI.Api.Tests/Gateway*Tests.cs
docs/pt/features.md
docs/en/features.md
docs/pt/security.md ou docs/pt/SECRETS.md (conforme estrutura vigente)
docs/en/security.md ou docs/en/SECRETS.md
```

## 4. Requirements

### RF-001: Escopo server-only explícito
- **Description:** O vault deve suportar um escopo/semântica `server` que representa credenciais utilizáveis somente por código servidor autorizado.
- **Rules:** `server` não pode ser combinado com `shell`, `terminal`, `eval` ou `scm`; ausência de escopo em novas gravações sensíveis deve ser decidida explicitamente pelo caller, não implicitamente pelo overload conveniente.
- **Input → Output:** gravação com escopo `server` → segredo persistido criptografado e marcado como server-only.

### RF-002: Broker server-side autorizado
- **Description:** Deve existir uma camada única para resolver segredos server-only, consumida apenas por serviços servidor-side autorizados.
- **Rules:** a camada não é exposta como builtin tool, endpoint público, shell helper, template ou payload de modelo; chamadas devem registrar auditoria mínima com consumer, key/ref, timestamp e resultado sem incluir valor.
- **Input → Output:** consumer autorizado + ref → valor em memória no processo servidor; consumer não autorizado → denial auditado.

### RF-003: Bloqueio de injeção em processos do agente
- **Description:** `AgentSecretsEnvService` deve falhar fechado para segredos server-only.
- **Rules:** mesmo se o nome da chave for conhecido, o valor não entra em env de shell, terminal, eval, SCM, subprocesso, browser ou artifact; não pode haver bypass por surface nulo.
- **Input → Output:** surface `shell|terminal|eval|scm` + chave server-only → variável omitida e evento auditado.

### RF-004: Migração dos segredos server-only existentes
- **Description:** Segredos persistidos para `GatewayChannel.SecretRef`/`VerificationSecretRef` e signing secrets de `AutomationHook.Secret` devem ser migrados para server-only.
- **Rules:** migration/backfill deve ser idempotente; não copiar nem logar valores; plaintext legado só pode ser removido depois de migração verificada; se uma entrada estiver ausente/corrompida, preservar erro operacional sem destruir o registro; novas gravações de signing secret usam referência server-only, não coluna plaintext nova.
- **Input → Output:** base existente → refs de gateway/hooks classificadas como server-only.

### RF-005: Compatibilidade funcional dos conectores
- **Description:** Slack, Teams e Telegram devem continuar validando inbound e autenticando outbound usando resolução server-side.
- **Rules:** nenhum adapter pode depender de injeção no ambiente de processo; falha de resolução deve falhar fechado e produzir erro operacional genérico.
- **Input → Output:** evento válido de gateway → processamento normal; evento com segredo ausente → 401/erro controlado sem vazar detalhe.

### RF-006: API e UI não vazam o novo modo
- **Description:** APIs de secrets/gateway não devem retornar valores de segredos server-only.
- **Rules:** respostas podem expor metadados e escopo, nunca valor; UI deve impedir seleção/uso indevido se houver edição de escopo.
- **Input → Output:** leitura de metadata → escopo visível; valor sempre omitido.

**Business rules / invariants:**
- Nenhum segredo server-only pode aparecer em logs, auditoria, artifacts, diffs, prompt, tool result, variável de ambiente de subprocesso ou response body.
- Ausência de consumer autorizado é denial por padrão.
- O vault criptografado em repouso continua obrigatório; esta SPEC não reduz nenhuma proteção existente.

## 5. API Contract (if applicable)

Nenhum endpoint público novo é obrigatório. Se metadados de escopo forem expostos em endpoints existentes, a resposta deve incluir apenas classificação/escopo, nunca valor. Erros esperados: `400` para combinação inválida de escopos, `401/403` para auth/autorização, `404` para chave inexistente.

## 6. Acceptance Criteria

- [x] **Given** um segredo marcado como server-only **when** uma tool shell/eval/terminal tenta usá-lo pelo nome **then** a variável não é injetada e a tentativa é auditada sem valor.
- [x] **Given** um gateway Slack/Teams/Telegram migrado **when** chega um evento válido **then** a validação/autenticação continua funcionando sem injetar a credencial em processo de usuário.
- [x] **Given** uma base anterior com segredos de gateway/hooks sem escopo explícito **when** a migration executa **then** as refs ficam server-only de forma idempotente e plaintext legado é removido apenas após verificação.
- [x] **Given** um caller não autorizado **when** tenta resolver uma ref server-only pelo broker **then** recebe denial genérico e o valor nunca é retornado.
- [x] **Given** logs/auditoria da operação **when** inspecionados **then** contêm apenas metadata e nunca o segredo.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Escopo misto | `server` + `shell` | `400`/rejeição na gravação |
| Ref ausente | gateway/hook aponta para chave inexistente | falha fechado, sem criar valor fake |
| Migration repetida | rodar duas vezes | sem duplicar/alterar valor |
| Hook/tool conhece nome | `printenv MINHA_CHAVE` | variável ausente |
| Consumer interno novo | não está na allowlist | denial auditado |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** ler os arquivos da seção 3 e mapear todos os fluxos de gravação/resolução de segredos.
- [x] **T2 — Modelo e migration:** implementar o escopo server-only e backfill idempotente dos refs de gateway/hooks.
- [x] **T3 — Broker e enforcement:** implementar resolução server-side autorizada e bloqueio de injeção em processos.
- [x] **T4 — Gateway:** adaptar Slack/Teams/Telegram para usar a resolução server-side.
- [x] **T5 — Testes red→green:** adicionar testes de não-exfiltração, migração, compatibilidade e auditoria.
- [x] **T6 — Documentação bilíngue:** atualizar docs operacionais pt/en e `features.md`.
- [x] **T7 — Validation:** build Release, testes focados, suíte API, migration SQL/drift guards e PR.

**7.1 Validation strategy by type/stack**

- .NET: testes unitários e de integração; cobertura não pode cair.
- Segurança: teste negativo explícito para shell/eval/terminal e revisão de logs por ausência de segredo.
- Migration: validação idempotente e SQL gerado, se aplicável.

## 8. Organization Guardrails

- Nunca commitar segredos, `.env`, tokens ou bancos SQLite.
- Não modificar `.github/workflows/` nesta fatia.
- Não usar suppressions/NOSONAR/ExcludeFromCodeCoverage.
- Não logar valores sensíveis; mensagens de erro devem ser genéricas.
- Todo tratamento assíncrono usa `async/await` com sufixo `Async`.

## 9. Definition of Done

- [x] Todos os requisitos implementados.
- [x] Todos os acceptance criteria cobertos por testes ou evidência equivalente.
- [x] Edge cases tratados.
- [x] Build e testes passam localmente; cobertura não regrediu.
- [x] Migration/backfill validada.
- [x] Logs/auditoria não contêm segredos.
- [x] Documentação pt-BR/en-US atualizada.

**Next action after DoD is complete:** delivered and archived.

## Delivered

- Implementação entregue na `main` pelo PR #1001 (merge `0c043444`): escopo interno `server`, broker com allowlist estática `gateway`/`automation-hook`, auditoria metadata-only antes da liberação, bloqueio de injeção em shell/terminal/eval/SCM e impedância de conversão de entradas server-only para escopos de processo.
- Gateway Slack/Teams/Telegram passou a gravar e resolver credenciais por referência server-only; hooks de automação passaram a gravar signing secrets novos no vault, resolver assinatura pelo broker e remover a entrada do vault quando o hook é excluído.
- Backfill idempotente no startup migra refs de gateway e signing secrets legados com verificação antes de limpar plaintext; entradas ausentes, corrompidas ou não verificadas são preservadas e auditadas sem valores.
- Migration EF aditiva adiciona `AutomationHooks.SecretRef` e metadata de auditoria; rollback de hooks migrados falha fechado com segredo aleatório desconhecido em vez de transformar webhooks em unsigned.
- Hardening de revisão incluído: metadata estrutural de PR review não é corrompida por redação, payloads JSON válidos grandes não são truncados antes do scrub, e formulários Unicode-escaped de signing secrets são mascarados antes de persistir prompts.
- Validação final do PR: CI 26 checks verdes, 0 falhas, Qodana/Qodana Community limpos, `Tests + Coverage Gate (NUnit)` verde; validação local do follow-up final foi build Release limpo e 116/116 testes focados verdes.
- Permanecem fora desta entrega, por escopo: KMS/HSM/Vault corporativo, rotação automática externa, sandbox/outposts e redisenho completo de superfícies legadas fora dos consumers `gateway`/`automation-hook`.

## Open Questions / Pending Ambiguity

- Decisão implementada: `server` é um escopo persistido com validação estrutural que impede combinação com escopos de processo e impede conversão posterior de entradas server-only para processos.
- Decisão implementada: a allowlist de consumers é estática em código (`gateway` e `automation-hook`) nesta fatia; configuração futura exigiria nova SPEC motivada por necessidade real.

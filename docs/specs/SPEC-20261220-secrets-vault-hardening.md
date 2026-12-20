# SPEC-20261220-secrets-vault-hardening

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `secrets-vault-hardening` |
| Type | Feature / Security hardening |
| Stack | .NET 10 / ASP.NET Core / EF Core SQLite |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/20261220-secrets-vault-hardening` |
| Ticket | não criado — implementação direta aprovada pelo usuário em 2026-12-20 após aprovação da especificação arquitetural SEC-1 |
| Status | Done |

## 1. User Story

**As a** administrador ou usuário do OpenWebUiCode self-hosted
**I want** que os segredos do vault sejam criptografados antes de persistir no SQLite, com migração compatível e re-criptografia operacional
**So that** um dump do banco não exponha tokens, chaves OAuth ou credenciais injetadas nos processos do agente.

**Problem context:**
`UserSecretsService` já implementa vault write-only, escopos de injeção e scrubbing, mas os valores são serializados em texto claro no kv `ConfigEntries.ValueJson`. A especificação arquitetural aprovada (`SEC-1`) exige application-level encryption, abstração de key provider, formato versionado, migração lazy/explicita, rotação/re-encrypt e auditoria sem valores.

## 2. Scope

**In scope:**

- Criptografia application-level dos valores persistidos por `UserSecretsService` usando ASP.NET Core Data Protection como provider self-hosted default.
- Abstração `ISecretValueProtector` para permitir provider futuro (KMS/KeyVault) sem reescrever o vault.
- Versionamento de formato por secret: `v1` plaintext legado e `v2:aspnet-dataprotection` criptografado.
- Migração lazy por escrita no nível afetado e migração/re-criptografia explícita via endpoint administrativo.
- Re-encrypt sem reentrada manual de secrets, preservando entradas ilegíveis sem sobrescrevê-las.
- Auditoria durável de acesso/injeção por usuário/escopo/superfície, sem nomes ou valores de secrets.
- Endpoints de auditoria para o próprio usuário e para admin.
- Testes NUnit unitários e de API cobrindo criptografia, legado, rotação, fail-closed, endpoints e invariantes write-only/scrubbing.
- Documentação EN/PT da operação de re-encrypt e do formato de armazenamento.

**Out of scope:**

- KMS, Azure KeyVault, HashiCorp Vault ou integração cloud concreta.
- Criptografia de outros kv/configs fora de `UserSecretsService` (ex.: provider BYOK ou tokens GitHub gravados fora do vault).
- UI de administração para re-encrypt/auditoria.
- Sandbox/container isolation, Outposts ou remote workers.
- Mudança de scopes, regras de autorização ou comportamento write-only existentes.
- Retention/cleanup automático da auditoria nesta fatia.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Services/UserSecretsService.cs` — leitura/escrita do vault, decrypt transparente, encrypt antes de persistir e re-encrypt explícito.
- `src/OpenWebUI.Infrastructure/Services/SecretValueProtector.cs` — nova abstração e implementação ASP.NET Core Data Protection.
- `src/OpenWebUI.Infrastructure/Services/AgentSecretsEnvService.cs` — auditoria de acesso/injeção por superfície.
- `src/OpenWebUI.Domain/Entities.cs` e `src/OpenWebUI.Infrastructure/Data/AppDbContext.cs` — entidade/DbSet de auditoria durável.
- `src/OpenWebUI.Infrastructure/Migrations/` — migration EF Core da tabela de auditoria.
- `src/OpenWebUI.Api/Program.cs` — registro do protector no DI.
- `src/OpenWebUI.Api/Endpoints/SecretEndpoints.cs` — endpoints admin de re-encrypt e auditoria.
- `src/OpenWebUI.Application/Contracts/SecretsContracts.cs` — contratos de auditoria/re-encrypt.
- `tests/OpenWebUI.Api.Tests/` — novos testes e atualização dos constructors de `UserSecretsService`.
- `docs/en/`, `docs/pt/` — documentação operacional.

**Files to read before implementing:**

- `CLAUDE.md` · `.claude/rules/global-rules.md`
- `src/OpenWebUI.Infrastructure/Services/UserSecretsService.cs`
- `src/OpenWebUI.Infrastructure/Services/ConfigService.cs`
- `src/OpenWebUI.Infrastructure/Services/AgentSecretsEnvService.cs`
- `src/OpenWebUI.Api/Endpoints/SecretEndpoints.cs`
- `src/OpenWebUI.Api/Program.cs`
- `tests/OpenWebUI.Api.Tests/UserSecretsTests.cs`
- `tests/OpenWebUI.Api.Tests/CoverageRound2Tests.cs`
- `tests/OpenWebUI.Api.Tests/McpOAuthServiceTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261220-secrets-vault-hardening.md
src/OpenWebUI.Infrastructure/Services/SecretValueProtector.cs
src/OpenWebUI.Infrastructure/Services/UserSecretsService.cs
src/OpenWebUI.Infrastructure/Services/ConfigService.cs
src/OpenWebUI.Infrastructure/Services/AgentSecretsEnvService.cs
src/OpenWebUI.Infrastructure/Services/SecretAccessAuditService.cs
src/OpenWebUI.Domain/Entities.cs
src/OpenWebUI.Infrastructure/Data/AppDbContext.cs
src/OpenWebUI.Infrastructure/Migrations/*
src/OpenWebUI.Application/Contracts/SecretsContracts.cs
src/OpenWebUI.Api/Program.cs
src/OpenWebUI.Api/Endpoints/SecretEndpoints.cs
tests/OpenWebUI.Api.Tests/*
docs/en/*
docs/pt/*
```

## 4. Requirements

### RF-001: Application-level encryption no vault

- Todo valor novo gravado por `UserSecretsService` deve ser criptografado antes da serialização no kv.
- O formato persistido deve marcar `Protection` como `v2:aspnet-dataprotection`.
- `GetUserSecretsAsync`, `GetGlobalSecretsAsync`, `ResolveEntriesAsync`, `ResolveValuesAsync` e listagens devem continuar devolvendo/resolvendo plaintext somente em memória para consumidores internos autorizados.
- A API pública deve continuar write-only e nunca serializar valores.

### RF-002: Abstração de key provider

- Criar `ISecretValueProtector` com `Format`, `CanUnprotect`, `Protect` e `Unprotect` (`CanUnprotect` permite provider futuro ler formatos legados sem reescrever o vault).
- Implementar `DataProtectionSecretValueProtector` usando `IDataProtectionProvider` e purpose isolado.
- Registrar a implementação default no DI; a chave já deve permanecer persistida em `data/dataprotection-keys` conforme `Program.cs`.
- Nenhum consumidor do vault deve depender diretamente de ASP.NET Core Data Protection.

### RF-003: Compatibilidade e formato versionado

- Secrets legados sem metadata ou com `Protection=v1` continuam legíveis como plaintext.
- Formatos desconhecidos ou ciphertext inválido falham closed com erro que não contenha o valor.
- Nenhum plaintext legado pode ser regravado por operações normais do vault.

### RF-004: Migração lazy e explícita

- Qualquer upsert/delete que regrave o dicionário de um nível deve criptografar também as entradas legadas restantes daquele nível.
- Criar método de serviço para re-criptografar o vault global e todos os vaults `u:{userId}:secrets` sem exigir reentrada manual.
- O método deve preservar entradas ilegíveis e reportar contagens de níveis, migrados, re-criptografados e falhas.
- Criar endpoint admin `POST /api/v1/configs/secrets/reencrypt`.

### RF-005: Rotação/re-encrypt

- Re-encrypt deve usar o provider atual e produzir novos ciphertexts, inclusive para entradas já criptografadas.
- Após re-encrypt, os valores originais devem continuar resolvendo corretamente.
- O design não pode exigir que o usuário saiba ou reentre os valores.

### RF-006: Auditoria de acesso/injeção

- Registrar evento durável quando um vault não vazio for resolvido para env de processo, com `userId` quando aplicável, nível (`merged`/`global`), ação (`inject`/`resolve`/`reencrypt`), superfície, contagem de variáveis injetadas e timestamp.
- Nunca registrar valores nem nomes de secrets.
- Expor `GET /api/v1/secrets/audit` para o próprio usuário e `GET /api/v1/configs/secrets/audit` para admin.
- Registrar evento agregado de manutenção quando re-encrypt for executado.

### RF-007: Invariantes existentes

- Nomes reservados, limites, scopes, merge global→user e scrubbing continuam inalterados.
- O scrub deve continuar cobrindo plaintext resolvido, inclusive secrets fora do scope de injeção.
- Nenhum log, telemetria, erro, auditoria ou artifact pode conter valor de secret.

## 5. API Contract

### `POST /api/v1/configs/secrets/reencrypt`

**Auth:** admin autenticado.

**Response (success):**

```json
{
  "levels": 3,
  "migrated": 2,
  "reencrypted": 7,
  "failed": 0
}
```

**Expected errors:** `401` unauthenticated, `403` non-admin.

### `GET /api/v1/secrets/audit?take=50`

**Auth:** usuário autenticado.

**Response (success):** array ordenado do mais recente ao mais antigo:

```json
[
  {
    "id": "guid",
    "userId": "user-guid",
    "level": "merged",
    "action": "inject",
    "surface": "shell",
    "count": 2,
    "createdAt": 1790000000
  }
]
```

### `GET /api/v1/configs/secrets/audit?take=100`

**Auth:** admin autenticado. Mesmo response shape do endpoint de usuário, sem filtro por usuário.

## 6. Acceptance Criteria

- [x] **Given** um secret novo gravado pelo endpoint, **when** o JSON bruto do kv é inspecionado, **then** o plaintext não aparece e o registro declara o formato criptografado.
- [x] **Given** um secret legado v1 plaintext no kv, **when** valores são resolvidos, **then** o plaintext continua funcionando sem reentrada manual.
- [x] **Given** um nível contendo plaintext legado, **when** qualquer secret desse nível é atualizado/removido, **then** a escrita resultante não contém plaintext legado.
- [x] **Given** secrets migrados e não migrados, **when** admin chama reencrypt, **then** os ciphertexts mudam, os valores continuam resolvendo e as contagens são retornadas.
- [x] **Given** ciphertext inválido/adulterado ou formato desconhecido, **when** o vault é resolvido, **then** a operação falha closed sem expor valor.
- [x] **Given** vault não vazio resolvido para shell/eval/terminal/scm, **when** a auditoria é consultada, **then** há evento com usuário/nível/ação/superfície/count e sem nomes/valores.
- [x] **Given** usuário não admin, **when** acessa reencrypt ou auditoria global, **then** recebe `403`.
- [x] **Given** endpoints existentes de listagem, **when** responses são serializadas, **then** nenhum plaintext ou ciphertext de secret é exposto.

## 7. Task Plan

- [x] **T1 — Discovery:** confirmar formato atual, constructors, DataProtection e testes existentes.
- [x] **T2 — Red tests:** escrever testes de criptografia, legado, reencrypt, fail-closed, API e auditoria antes da implementação.
- [x] **T3 — Core crypto:** implementar `ISecretValueProtector`, integração no vault, versionamento e escrita criptografada.
- [x] **T4 — Reencrypt:** implementar enumeração de vaults, método de re-criptografia e endpoint admin.
- [x] **T5 — Audit:** implementar entidade/migration/service/endpoints e instrumentação de `AgentSecretsEnvService`.
- [x] **T6 — Docs:** documentar EN/PT formato, operação de reencrypt, limitações e comportamento legado.
- [x] **T7 — Validation:** build Release, testes focados, suíte relevante/full conforme custo, drift guards aplicáveis.
- [x] **T8 — Done + PR:** completar DoD, marcar SPEC Done e abrir PR.

**7.1 Validation strategy**

- Unit tests para crypto/formato/compatibilidade e regras do vault.
- Integration tests para endpoints, auditoria e invariantes write-only.
- `dotnet build OpenWebUI.slnx --configuration Release` sem warnings novos.
- `dotnet test tests/OpenWebUI.Api.Tests` completo ou, se inviável por tempo, testes focados mais justificativa explícita e CI como gate.
- Cobertura não pode diminuir.

## 8. Organization Guardrails

- Nunca commit direto em `main`; usar a branch do metadata.
- Não modificar `.github/workflows/` nesta fatia.
- Nunca commitar secrets, `.env`, `webui.db` ou bases SQLite.
- Não usar `--no-verify` ou `--force` sem aprovação explícita.
- Não adicionar suppressions/`NOSONAR`/`ExcludeFromCodeCoverage`.
- Mudanças seguem TDD estrito: teste falhando antes de produção quando aplicável.
- Não expandir escopo para KMS/cloud nem criptografia de kv fora do vault.

## 9. Definition of Done

- [x] RF-001…RF-007 implementados.
- [x] Todos os acceptance criteria cobertos por testes ou evidência equivalente.
- [x] Edge cases de legado, ciphertext inválido, formato desconhecido, falha de reencrypt e não-admin tratados.
- [x] Build, lint/testes e migration validation passam localmente.
- [x] Guardrails da seção 8 respeitados.
- [x] Logs/auditoria não contêm valores nem nomes de secrets.
- [x] Documentação EN/PT atualizada.
- [x] SPEC atualizada com evidências e marcada Done antes do PR.

## Delivered

- Implementação entregue na branch `devin/20261220-secrets-vault-hardening` cobrindo RF-001…RF-007: encryption-at-rest versionada, migração compatível, re-encrypt admin, fail-closed e auditoria sem nomes/valores.
- `dotnet build OpenWebUI.slnx --configuration Release`: verde, 0 warnings e 0 erros.
- `dotnet test tests/OpenWebUI.Api.Tests --no-restore -v minimal`: verde — 4078 passed, 0 failed, 8 skipped, 4086 total (29m09s).
- Migration `20261220144115_SecretAccessAuditsAndVaultHardening` validada por script SQL: cria apenas `SecretAccessAudits` e os índices por `CreatedAt`/`UserId,CreatedAt`; rollback remove a tabela.
- Drift guards executados: `check-css-classes.py`, `check-form-a11y.py`, `check-i18n-parity.py` e `check-spec-status.py` verdes.
- Documentação EN/PT atualizada com formato v2, backup/restrição do key ring, migração/re-encrypt e limites dessa fatia.

## Open Questions / Pending Ambiguity

- Nenhuma. A frente SEC-1 foi explicitamente aprovada pelo usuário; KMS/KeyVault concreto permanece fora de escopo como provider futuro.

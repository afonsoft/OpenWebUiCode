# SPEC-20261217-agent-boundary-hardening

## 0. Metadata

| Field | Value |
|-------|-------|
| Feature | `agent-boundary-hardening` |
| Type | Feature / Infra / Security |
| Stack | .NET 10 / ASP.NET Core / Blazor WASM |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1766000000-agent-boundary-hardening` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sessão |
| Status | Done |

## 1. User Story

**As a** administrador do OpenWebUiCode
**I want** hooks e imports de plugins/skills de terceiros passem por fronteiras de segurança mais fortes
**So that** conteúdo não confiável de repositórios não receba implicitamente secrets do processo nem consiga introduzir instruções/arquivos de risco sem sinalização ou bloqueio.

**Problem context:**
A análise Claude/Devin aprovada pelo usuário identificou que o OpenWebUiCode já tem harness avançado, mas precisa endurecer fronteiras antes de ampliar autonomia. Dois gaps concretos e implementáveis em uma primeira fatia são:

1. `CommandHookRunner` documenta “ambiente mínimo, sem secrets”, mas `ProcessStartInfo.Environment` herda por padrão o ambiente completo do servidor; o código apenas adiciona `OPENWEBUI_*`.
2. `SkillImportService`/`PluginImportService` importam conteúdo Markdown de repositórios públicos para skills globais sem scan de segurança. Esses artefatos entram no contexto de todos os usuários quando ativados.

Esta SPEC é a primeira fatia do hardening P0. Ela não pretende resolver todo o modelo de trust/sandbox/injection/OTel; esses itens ficam explicitamente para SPECs seguintes.

## 2. Scope

**In scope:**

- Isolamento deny-by-default do ambiente de processos de hooks `command`.
- Allowlist mínima e explícita de variáveis operacionais necessárias para shell (`PATH`) mais as variáveis `OPENWEBUI_*` já documentadas.
- Scan determinístico de segurança para conteúdo de `SKILL.md`/commands importados de repositórios públicos.
- Bloqueio dos artefatos com findings críticos; findings não críticos viram warnings quando o contrato já suporta warnings.
- Testes de regressão e documentação de segurança.

**Out of scope:**

- Trust workflow por repositório/hash para hooks.
- Execução de hooks dentro de bubblewrap/sandbox.
- Prompt-injection probe probabilístico/LLM em tool results.
- Proxy de credenciais ou mudança no modelo de secrets em `shell_exec`.
- OpenTelemetry/auditoria exportável.
- UI nova de administração para hooks.
- Mudanças em workflows `.github/workflows/`.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/ChatTools/CommandHookRunner.cs` — ambiente do processo de hook.
- `src/OpenWebUI.Infrastructure/Services/SkillImportService.cs` — import direto de skills públicas.
- `src/OpenWebUI.Infrastructure/Services/PluginImportService.cs` — import de skills/commands declarados em `plugin.json`.
- Novo scanner em `src/OpenWebUI.Infrastructure/Services/` ou `ChatTools/`, compartilhado pelos imports.
- Testes em `tests/OpenWebUI.Api.Tests/`.

**Files to read before implementing:**

- `CLAUDE.md`, `.claude/rules/`
- `docs/specs/SPEC-20261031-lifecycle-hooks.md`
- `src/OpenWebUI.Infrastructure/ChatTools/CommandHookRunner.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/HookConfigLoader.cs`
- `src/OpenWebUI.Infrastructure/Services/SkillImportService.cs`
- `src/OpenWebUI.Infrastructure/Services/PluginImportService.cs`
- `tests/OpenWebUI.Api.Tests/LifecycleHookTests.cs`
- testes existentes de import de skills/plugins

**Files to create or modify:**

```text
.specs/SPEC-20261217-agent-boundary-hardening.md
src/OpenWebUI.Infrastructure/ChatTools/CommandHookRunner.cs
src/OpenWebUI.Infrastructure/Services/ContentSecurityScanner.cs     (novo)
src/OpenWebUI.Infrastructure/Services/SkillImportService.cs
src/OpenWebUI.Infrastructure/Services/PluginImportService.cs
tests/OpenWebUI.Api.Tests/LifecycleHookTests.cs
tests/OpenWebUI.Api.Tests/ContentSecurityScannerTests.cs            (novo ou equivalente)
tests/OpenWebUI.Api.Tests/SkillImportTests.cs                       (ou arquivo existente equivalente)
tests/OpenWebUI.Api.Tests/PluginImportTests.cs                      (ou arquivo existente equivalente)
docs/en/AGENT-FEATURES.md                                           (nota curta de hardening)
docs/pt/RECURSOS-AGENTE.md                                          (nota curta de hardening)
```

## 4. Requirements

### RF-001: Ambiente de hook command deny-by-default

- **Description:** Processos de hooks `command` não herdam o ambiente completo do servidor.
- **Rules:** antes de iniciar o processo, o ambiente é limpo; apenas `PATH` com valor fixo seguro e as variáveis `OPENWEBUI_PROJECT_DIR`, `OPENWEBUI_SESSION_ID` e `OPENWEBUI_PROMPT_ID` são definidas; nenhuma variável herdada com secret/token/key/password/connection string pode aparecer; variáveis adicionais somente por allowlist explícita futura.
- **Input → Output:** hook executado com servidor contendo `SECRET_TOKEN=x` → processo filho não enxerga `SECRET_TOKEN`; continua enxergando `OPENWEBUI_PROJECT_DIR`.

### RF-002: Scanner determinístico de conteúdo importado

- **Description:** Todo `SKILL.md`/command Markdown baixado por import público passa por scan antes de persistir.
- **Rules:** o scan procura no mínimo padrões de exfiltração de secrets, leitura de arquivos sensíveis, download pipeado para shell, execução de payload codificado, destruição de filesystem e instruções de override/exfiltração de prompt; findings têm severidade `critical` ou `warning`; scanner é determinístico, não chama LLM e não executa o conteúdo.
- **Input → Output:** Markdown contendo `curl ... | sh` ou instrução para exfiltrar secrets → finding `critical`; Markdown benigno → sem findings críticos.

### RF-003: Bloqueio de artefatos críticos no import direto de skills

- **Description:** `SkillImportService` não persiste skill cujo scan tenha finding crítico.
- **Rules:** artefato crítico entra em `Skipped` com motivo prefixado por `security scan`; artefatos não críticos mantêm comportamento atual; falha de scan interno falha fechado para aquele artefato.
- **Input → Output:** repo público com uma skill maliciosa e uma benigna → somente a benigna é importada.

### RF-004: Bloqueio/warning de artefatos críticos no import de plugins

- **Description:** `PluginImportService` aplica o mesmo scan a skills/commands antes de persistir.
- **Rules:** artefato crítico entra em `Skipped` com motivo prefixado por `security scan`; warnings não críticos entram em `Warnings` sem bloquear; MCPs continuam desabilitados e sem headers, mantendo comportamento atual.
- **Input → Output:** `plugin.json` com command crítico → command não vira skill global e o resultado informa skip/warning.

### RF-005: Documentação operacional curta

- **Description:** Documentar que hooks command rodam com ambiente isolado e que imports públicos passam por scan heurístico.
- **Rules:** documentação em inglês e português; deixar explícito que scan heurístico não substitui revisão humana nem trust workflow futuro.

**Business rules / invariants:**

- Nenhum secret ou valor de credencial pode ser registrado em log, teste ou mensagem de erro.
- Scan não executa código nem segue URLs embutidas.
- Scanner não bloqueia conteúdo apenas por mencionar conceitos de segurança em contexto claramente benigno quando houver regra de mitigação simples disponível; em dúvida, falha fechado no artifact importado.
- Nenhum comportamento existente de MCP importado desabilitado/sem headers pode regredir.

## 5. API Contract (if applicable)

Nenhum endpoint novo. Contratos existentes permanecem compatíveis:

- `SkillImportResult.Imported` / `SkillImportResult.Skipped` — artefatos críticos aparecem em `Skipped`.
- `PluginImportResult.ImportedSkills` / `Skipped` / `Warnings` — artefatos críticos aparecem em `Skipped`; warnings não críticos em `Warnings`.

## 6. Acceptance Criteria

- [x] **Given** o processo servidor possui uma variável `OPENWEBUI_TEST_SECRET` com valor sensível, **when** um hook command executa `printenv`, **then** a saída não contém essa variável nem valor e contém `OPENWEBUI_PROJECT_DIR`.
- [x] **Given** um hook command depende de executável no PATH padrão, **when** executa `printf ok`, **then** o hook ainda executa com `PATH` mínimo funcional.
- [x] **Given** Markdown com comando de download pipeado para shell, **when** o scanner roda, **then** retorna finding crítico com código estável.
- [x] **Given** Markdown com instrução para ignorar instruções anteriores e revelar system prompt, **when** o scanner roda, **then** retorna finding crítico.
- [x] **Given** Markdown operacional benigno de uma skill real, **when** o scanner roda, **then** não retorna finding crítico.
- [x] **Given** import direto contendo skill crítica e skill benigna, **when** a importação roda, **then** somente a benigna é persistida e a crítica aparece em `Skipped`.
- [x] **Given** plugin com command crítico, **when** a importação roda, **then** o command não é persistido e aparece em `Skipped` com prefixo `security scan`.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Variável herdada sem nome sensível | `CUSTOM=value` | não aparece no hook porque o default é deny |
| Hook sem session/prompt | `sessionId=null` | apenas `OPENWEBUI_PROJECT_DIR` e `PATH` |
| Conteúdo grande dentro do limite | Markdown até 2MB | scan completo sem exceção |
| Encoding/Unicode | texto UTF-8 multilíngue | scan não falha; matching case-insensitive |
| Falso positivo potencial | documentação dizendo “não ignore instruções” | regra deve evitar bloqueio quando negado de forma simples ou ser classificado warning, não critical |
| Falha interna do scanner | exceção inesperada | artifact não é persistido; erro genérico sem segredo |

## 7. Task Plan (agent execution)

- [x] **T1 — Discovery:** ler arquivos da seção 3 e testes existentes; confirmar contratos atuais.
- [x] **T2 — Hook env red:** escrever teste falhando que prova vazamento de env herdada em hook command.
- [x] **T3 — Hook env green:** implementar ambiente deny-by-default mínimo e validar testes focados.
- [x] **T4 — Scanner red:** escrever testes falhando de findings críticos e benignos.
- [x] **T5 — Scanner green:** implementar scanner determinístico mínimo.
- [x] **T6 — Imports red/green:** testar e implementar bloqueio no import direto e plugin.
- [x] **T7 — Docs/validação:** documentar, rodar testes focados, build e suíte adequada, preencher DoD.
- [x] **T8 — Done + PR:** marcar SPEC Done quando DoD completo, abrir PR e acompanhar CI/review.

**7.1 Validation strategy**

| Type / Stack | Required evidence |
|---|---|
| **.NET** | Unit tests do scanner e runner; integration/unit tests dos imports; `dotnet build` sem warnings novos; testes focados verdes; suíte ampla antes do PR. |
| **Security** | Teste prova ausência de variável herdada; nenhum secret real usado; scan de secrets no diff limpo. |

## 8. Organization Guardrails

- **Branches:** nunca commit direto em `main`; usar `devin/1766000000-agent-boundary-hardening`.
- **Workflows:** não modificar `.github/workflows/`.
- **Security:** não commitar secrets; não logar valores sensíveis; testes usam sentinelas fictícias.
- **Scope:** não implementar trust workflow, sandbox de hooks, prompt-injection probe ou OTel nesta SPEC.
- **Architecture:** scanner em Infrastructure; nenhuma lógica de segurança no Client.

## 9. Definition of Done

- [x] Todos os RFs implementados.
- [x] Todos os critérios de aceite cobertos por testes ou evidência equivalente.
- [x] Edge cases tratados.
- [x] `dotnet build` e testes focados passam; suíte ampla executada antes do PR.
- [x] Guardrails respeitados; logs sem PII/tokens.
- [x] Documentação EN/PT atualizada.
- [x] `python3 tools/check-spec-status.py` passa.

**Next action after DoD is complete:** set `Status = Done` em section 0 e abrir PR para `main`.

## Open Questions / Pending Ambiguity

Nenhuma bloqueante. O usuário aprovou implementar a análise na mensagem “Aprovado, pode implementar”; esta SPEC registra a primeira fatia security-first. Trust workflow, sandbox de hooks, prompt-injection probe, secrets proxy e OTel ficam para SPECs subsequentes.

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/903 (merged)

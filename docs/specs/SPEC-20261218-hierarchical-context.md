# SPEC-20261218-hierarchical-context

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `hierarchical-context` |
| Type | Feature / API / Refactor |
| Stack | .NET 10 / ASP.NET Core Minimal APIs |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797588200-hierarchical-context` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sessão |
| Status | Done |

## 1. User Story

**As a** usuário do chat agente em repositórios grandes ou monorepos
**I want** instruções específicas de subdiretório e regras com escopo de path carregadas somente quando relevantes
**So that** o agente siga convenções locais sem pagar tokens por instruções de áreas do repositório que não está tocando.

**Problem context:**
A análise Claude/Devin aprovada identificou que o OpenWebUiCode carrega eagermente `AGENTS.md`/`CLAUDE.md` da raiz e todos os arquivos markdown de `.cursor/rules` e `.claude/rules`. Em monorepos, isso mistura instruções irrelevantes e desperdiça tokens. A v1 implementa carregamento hierárquico/path-scoped previsível: raiz continua estática; regras com `paths:` e instruções aninhadas são injetadas sob demanda quando tools de workspace tocam paths correspondentes.

## 2. Scope

**In scope:**

- Frontmatter YAML simples `paths:` em regras markdown de `.cursor/rules` e `.claude/rules`.
- Regras com `paths:` deixam de entrar no bloco estático de `project_instructions`.
- Matching glob relativo ao workspace: `*`, `?`, `**`, pattern sem slash como basename, `/` final como `**`; comparação case-insensitive.
- Descoberta lazy de `AGENTS.md`/`CLAUDE.md` em diretórios ancestrais de paths tocados, excluindo a raiz já carregada estaticamente.
- Injeção lazy central em resultados de built-in tools que recebem `path`/`paths` ou patch apply-patch com paths embutidos.
- Dedupe por arquivo de instrução por run/executor e limites determinísticos de tamanho.
- Testes unitários/integração e documentação EN/PT.

**Out of scope:**

- Nested `.claude/rules`/`.cursor/rules` em subdiretórios; v1 lê apenas os diretórios de regras da raiz.
- YAML completo, arrays aninhados, regex, negação de glob, imports ou recursão de includes.
- Reavaliação de aprovações/permissions antes de mutação; a injeção ocorre no output da tool.
- Carregar instruções de paths fora do workspace ou seguir symlinks.
- Alterar `README.md`, `.agents` ou `.claude` harness notes que hoje entram estaticamente.
- Mudanças de UI, workflows `.github/workflows/`, schema/migrations ou novos endpoints.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Infrastructure/Services/SkillDiscoveryService.cs` — filtrar regras path-scoped do carregamento estático.
- Novo `src/OpenWebUI.Infrastructure/Services/HierarchicalContextService.cs` — parsing/matching/discovery/dedupe/limits.
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs` — extrair paths dos argumentos e prefixar contexto lazy no output bounded.
- `src/OpenWebUI.Api/Program.cs` — registrar o serviço scoped.
- `tests/OpenWebUI.Api.Tests/` — testes red/green.
- `docs/en/AGENT-FEATURES.md` e `docs/pt/RECURSOS-AGENTE.md` — documentação do comportamento.

**Files to read before implementing:**

- `CLAUDE.md`, `.claude/rules/`
- `src/OpenWebUI.Infrastructure/Services/SkillDiscoveryService.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/FileBuiltinTools.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ApplyPatchBuiltinTool.cs`
- `src/OpenWebUI.Api/Program.cs`
- `tests/OpenWebUI.Api.Tests/SkillDiscoveryTests.cs`
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs`

**Files to create or modify:**

```text
.specs/SPEC-20261218-hierarchical-context.md
src/OpenWebUI.Infrastructure/Services/HierarchicalContextService.cs
src/OpenWebUI.Infrastructure/Services/SkillDiscoveryService.cs
src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs
src/OpenWebUI.Api/Program.cs
tests/OpenWebUI.Api.Tests/HierarchicalContextTests.cs
tests/OpenWebUI.Api.Tests/SkillDiscoveryTests.cs
tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs
docs/en/AGENT-FEATURES.md
docs/pt/RECURSOS-AGENTE.md
```

## 4. Requirements

### RF-001: Parsing de `paths:`

- **Description:** reconhecer frontmatter YAML simples no início da regra com `paths:` inline (`paths: [src/**/*.cs]`) ou lista YAML (`paths:` seguido de `- pattern`).
- **Rules:** parsing é case-insensitive para a chave, tolera espaços/aspas simples ou duplas, para no fim do frontmatter e não implementa YAML completo. Regra sem `paths:` permanece global/estática. Regra com `paths:` malformado ou vazio permanece global/estática para não desaparecer silenciosamente.
- **Input → Output:** markdown com frontmatter → lista de glob patterns normalizados ou vazia.

### RF-002: Matching glob determinístico

- **Description:** comparar patterns contra paths relativos POSIX (`/` separador) dentro do workspace.
- **Rules:** `*` não cruza `/`; `?` casa um caractere sem `/`; `**` cruza diretórios; pattern sem `/` casa basename em qualquer profundidade; pattern terminado em `/` equivale a prefixo recursivo; comparação case-insensitive; paths absolutos externos, traversal e pseudo-paths (`history://`, `ref://`) não casam.
- **Input → Output:** pattern + path relativo → bool estável/testável.

### RF-003: Carregamento estático filtrado

- **Description:** `LoadProjectInstructions` deve continuar carregando raiz `AGENTS.md`/`CLAUDE.md` e regras globais, mas pular regras com `paths:` válidas em `.cursor/rules` e `.claude/rules`.
- **Rules:** ordem/precedência/dedupe e orçamento atuais são preservados para o que permanece estático; nenhum arquivo novo é lido fora do workspace; comportamento sem frontmatter não muda.
- **Input → Output:** workspace com regra global e regra `paths:` → prompt estático contém só a global.

### RF-004: Descoberta lazy hierárquica

- **Description:** ao tocar um path, descobrir `AGENTS.md` e `CLAUDE.md` nos diretórios ancestrais do path, do mais externo ao mais interno, excluindo a raiz.
- **Rules:** se o path é arquivo, começa no diretório pai; se diretório, inclui o próprio diretório; apenas arquivos regulares dentro do workspace; symlinks são ignorados; erros de leitura não derrubam a tool.
- **Input → Output:** `src/api/Foo.cs` → candidatos `src/AGENTS.md`, `src/CLAUDE.md`, `src/api/AGENTS.md`, `src/api/CLAUDE.md` existentes.

### RF-005: Injeção central em built-in tools

- **Description:** `ToolExecutor` deve extrair paths dos argumentos e adicionar contexto lazy ao output das built-in tools de workspace.
- **Rules:** reconhecer `path` string, `paths` array de strings/objetos com `path`, e headers `*** Add/Update/Delete File:`/`*** Move to:` em `patch`; normalizar paths relativos e absolutos dentro do workspace; não injetar para pseudo-paths ou paths externos. Contexto deve ser adicionado após o bounding/truncation para não ser truncado fora, preferencialmente como prefixo do output retornado.
- **Input → Output:** `file_read`/`file_edit`/grep/apply_patch sobre path coberto → output contém bloco de instruções relevante; tool sem path permanece inalterada.

### RF-006: Dedupe e limites de token

- **Description:** cada arquivo de instrução/regra lazy é injetado no máximo uma vez por instância scoped de `ToolExecutor`.
- **Rules:** dedupe por path absoluto normalizado case-insensitive; concorrência segura; cap de 4 KiB por arquivo e 8 KiB por output; conteúdo truncado é sinalizado; erros de IO não propagam. A capa de dedupe é por run/executor, não global entre usuários.
- **Input → Output:** duas leituras de arquivos no mesmo diretório → instruções aparecem só na primeira.

### RF-007: Formato e segurança do bloco

- **Description:** output lazy deve ser claramente delimitado e identificado como instruções de repositório path-scoped.
- **Rules:** wrapper `<path_scoped_instructions>`; cada arquivo identificado por path relativo; não executar conteúdo, não expandir shell e não expor paths fora do workspace; conteúdo segue sendo untrusted repo content e não recebe privilégio adicional. Não seguir symlinks.
- **Input → Output:** arquivo correspondente → bloco XML-like legível pelo modelo e distinguível do conteúdo da tool.

### RF-008: Documentação e validação

- **Description:** documentar a sintaxe e limitações em EN/PT e cobrir comportamento com testes.
- **Rules:** testes red antes de produção; build Release limpo; testes focados verdes; drift de SPEC limpo; nenhum endpoint/workflow novo.

**Business rules / invariants:**

- Instruções path-scoped nunca devem desaparecer completamente: se inválidas, caem no comportamento global atual.
- Conteúdo lazy nunca é executado nem altera permissões/trust.
- O mecanismo é best-effort e não deve tornar tools mais lentas de forma perceptível nem falhar por erro de leitura.
- Root `AGENTS.md`/`CLAUDE.md` não é duplicado no lazy porque já está no system prompt.

## 5. API Contract

Nenhum endpoint novo ou shape externo de API é alterado. A mudança é interna ao prompt/tool-output do harness.

## 6. Acceptance Criteria

- [x] **Given** `.claude/rules/api.md` com `paths: [src/api/**]`, **when** `LoadProjectInstructions` roda, **then** essa regra não aparece no bloco estático.
- [x] **Given** a mesma regra, **when** uma tool lê `src/api/Foo.cs`, **then** o output inclui o conteúdo da regra.
- [x] **Given** a mesma regra, **when** uma tool lê `src/web/App.razor`, **then** o output não inclui essa regra.
- [x] **Given** `src/AGENTS.md` e `src/api/CLAUDE.md`, **when** uma tool lê `src/api/Foo.cs`, **then** ambos aparecem na ordem externo→interno.
- [x] **Given** instruções já injetadas, **when** outro arquivo do mesmo diretório é lido no mesmo executor, **then** elas não são repetidas.
- [x] **Given** `apply_patch` com `*** Update File: src/api/Foo.cs`, **when** executado, **then** o path embutido também ativa matching lazy.
- [x] **Given** path externo/traversal/pseudo-path, **when** extraído, **then** nenhuma instrução é injetada.
- [x] **Given** regra global sem `paths`, **when** instruções estáticas são carregadas, **then** comportamento atual é preservado.

**Edge cases:**

| Scenario | Input | Expected behavior |
| --- | --- | --- |
| Pattern basename | `*.cs` vs `src/api/Foo.cs` | casa |
| Pattern recursivo | `src/**` vs `src` ou `src/api/Foo.cs` | casa |
| `*` não cruza diretório | `src/*.cs` vs `src/api/Foo.cs` | não casa |
| Frontmatter inline | `paths: [src/**/*.cs, "tests/**"]` | ambos casam |
| Frontmatter lista | `paths:` + linhas `- src/**` | casa |
| Frontmatter vazio/malformado | `paths:` sem valores | regra permanece global |
| Symlink | `src/AGENTS.md` symlink | ignorado |
| Arquivo grande | regra >4 KiB | truncada com indicação |
| Tool sem path | web search/fetch | output inalterado |

## 7. Task Plan (agent execution)

- [x] **T1 — Red parsing/glob/static:** testes falhando para parser, matching e filtro estático.
- [x] **T2 — Green parsing/glob/static:** implementar helpers e filtro em `SkillDiscoveryService`.
- [x] **T3 — Red lazy/executor:** testes falhando de discovery hierárquica, dedupe, limits e extração de paths/patch no `ToolExecutor`.
- [x] **T4 — Green lazy/executor:** implementar `HierarchicalContextService`, registrar DI e integrar `ToolExecutor`.
- [x] **T5 — Docs/validação:** docs EN/PT, build, testes focados, guardas e PR.
- [x] **T6 — CI/review/pós-merge:** corrigir findings, merge condicional aprovado e verificar CI final.

**7.1 Validation strategy**

| Type / Stack | Required evidence |
|---|---|
| **API/.NET** | NUnit red/green focado; build Release limpo; testes de integração do executor com dummy tool. |
| **Segurança** | Testes de traversal/pseudo-path/symlink; nenhuma execução de conteúdo. |
| **Qualidade** | `git diff --check`, `python3 tools/check-spec-status.py`, CI/Qodana/Devin Review. |

## 8. Organization Guardrails

- Nunca commit direto em `main`; usar a branch do metadata.
- Não modificar `.github/workflows/` nesta fatia.
- Nunca commitar secrets, `.env`, `webui.db` ou bases SQLite.
- Não usar `--no-verify` ou `--force` sem aprovação explícita.
- Não adicionar suppressions/`NOSONAR`/`ExcludeFromCodeCoverage`.
- Mudanças seguem TDD estrito: teste falhando antes de produção.
- Conteúdo de repositório continua untrusted; nenhum conteúdo lazy pode executar comando ou alterar trust/permissões.

## 9. Definition of Done

- [x] Todos os requisitos RF-001…RF-008 implementados.
- [x] Testes novos/adaptados verdes localmente e no CI.
- [x] Build Release sem warnings.
- [x] Docs EN/PT atualizadas.
- [x] `python3 tools/check-spec-status.py` verde.
- [x] PR aberto com validação descrita.
- [x] Qodana/security verdes; findings de segurança corrigidos no follow-up #919, cuja Devin Review terminou sem findings.
- [x] Merge realizado e CI completo pós-merge verificado verde.
- [x] CI pós-merge da `main` verificado verde.
- [x] SPEC movida para `docs/specs/` com Status `Done` e seção `Delivered`.

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/918 (merged)
- Hardening pós-review/Qodana: https://github.com/afonsoft/OpenWebUiCode/pull/919 (merged)
- CI pós-merge na `main` verificado verde no commit `1649debb` (26 passaram / 0 falharam / 1 skipped).

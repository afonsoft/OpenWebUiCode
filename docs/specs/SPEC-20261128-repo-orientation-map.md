# SPEC-20261128-repo-orientation-map — orientação automática do repositório

## 0. Metadata

- **Feature**: `repo-orientation-map`
- **Type**: `Feature`
- **Stack**: .NET 10 / ASP.NET Core / EF Core / Blazor WASM
- **Repository**: `afonsoft/OpenWebUiCode`
- **Branch de implementação futura**: `feature/Devin-20261128-repo-orientation-map`
- **Ticket**: `[A DEFINIR]`
- **Status**: `Completed`

## 1. User Story

Como usuário do agente em repositórios médios/grandes, quero que o agente comece cada run com uma orientação compacta e atualizada do repositório, para que ele escolha os arquivos certos mais cedo, gaste menos tokens explorando e produza respostas mais precisas.

Problema atual: o OpenWebUiCode tem `code_search` híbrido, LSP e grep/glob, mas todos são reativos. O modelo precisa descobrir a arquitetura por tentativa e erro. Aider mostra o valor de um repo map compacto; Cursor documenta indexação semântica e Explore subagent como melhoria mensurável de accuracy.

## 2. Scope

### In scope

- Gerar um `RepoOrientationMap` token-budgeted por workspace/repositório.
- Extrair estrutura de diretórios, arquivos importantes, símbolos públicos, assinaturas, dependências internas e pontos de entrada.
- Cache incremental em SQLite/kv/artefato local com invalidação por hash/mtime/git diff.
- Atualização preguiçosa no primeiro uso da run e refresh em background quando o índice estiver velho.
- Contributor de prompt que injeta um resumo compacto quando houver repo binding e orçamento disponível.
- Tool `repo_map` para refresh/show/stats e fallback explícito.
- Telemetria estruturada: tempo de geração, arquivos cobertos, tokens estimados, hit/miss de cache.
- Testes NUnit para ranking, budget, invalidação, fallback sem embeddings/LSP e sanitização.

### Out of scope

- Tree-sitter completo ou edição estrutural AST (já avaliado/pulado em `SPEC-20261128-ast-tools`).
- Envio automático de código para serviço externo de embeddings sem consentimento.
- Compartilhamento de índice entre usuários/orgs (pode virar fase futura; exige ameaça-modelo própria).
- UI completa de exploração de símbolos.

## 3. Technical Context

Arquivos para ler antes da implementação:

- `src/OpenWebUI.Infrastructure/ChatTools/Tools/CodeSearchBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/Services/WorkspaceIndexService.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/Lsp*BuiltinTool.cs`
- `src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs`
- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolRegistry.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/PermissionRuleset.cs`
- `src/OpenWebUI.Infrastructure/Services/DeferredToolCatalog.cs`

Arquivos prováveis:

- novo `src/OpenWebUI.Infrastructure/Services/RepoOrientationService.cs`
- novo `src/OpenWebUI.Infrastructure/ChatTools/Tools/RepoMapBuiltinTool.cs`
- novo contributor em `src/OpenWebUI.Api/Completions/Contributors/`
- testes novos em `tests/OpenWebUI.Api.Tests/`

Decisão de design recomendada: usar LSP/workspace index como primeira fonte e heurísticas determinísticas como fallback; não adicionar tree-sitter nesta entrega.

## 4. Requirements

- **RF-001**: o sistema deve gerar um mapa com no máximo um orçamento configurável de tokens/chars, default seguro para não exceder 1–2% do contexto típico.
- **RF-002**: o mapa deve incluir: diretórios principais, arquivos importantes, símbolos públicos relevantes, assinaturas curtas e relações internas quando disponíveis.
- **RF-003**: arquivos grandes/binários/gerados/secrets devem ser excluídos por heurística e por denylist reutilizando regras existentes.
- **RF-004**: a geração deve ser incremental: arquivos inalterados reutilizam extração cacheada; alterações invalidam apenas os arquivos afetados e agregados dependentes.
- **RF-005**: o contributor deve injetar o mapa como contexto dinâmico cacheável quando apropriado, sem quebrar a fronteira static/dynamic de prompt cache.
- **RF-006**: `repo_map` deve suportar `op=show|refresh|stats` e ser read-only/plan-allowed.
- **RF-007**: se LSP/embeddings não estiverem disponíveis, o sistema deve degradar para estrutura+heurísticas sem falhar a run.
- **RF-008**: logs/telemetria não devem conter conteúdo sensível de arquivos, apenas paths, contagens e hashes truncados.
- **RF-009**: nenhum conteúdo de arquivo deve sair do host para embeddings ou análise sem provider já consentido/configurado.
- **RF-010**: testes devem cobrir orçamento, cache hit/miss, invalidação incremental, fallback e redação de secrets.

## 5. API Contract

Sem endpoint público obrigatório. A tool builtin deve retornar JSON estruturado:

```json
{
  "op": "show",
  "mode": "lsp|index|heuristic",
  "filesIndexed": 123,
  "symbols": 456,
  "estimatedTokens": 900,
  "cache": "hit|miss|partial",
  "map": "..."
}
```

## 6. Acceptance Criteria

- **Given** um repo .NET com centenas de arquivos, **when** uma run inicia com repo binding, **then** o prompt contém um mapa compacto com os projetos/arquivos mais importantes sem exceder o orçamento.
- **Given** cache válido e nenhuma alteração, **when** outra run inicia, **then** o mapa reutiliza cache e registra `cache=hit`.
- **Given** alteração em um arquivo, **when** o refresh ocorre, **then** somente o arquivo e agregados dependentes são recalculados.
- **Given** ausência de provider de embeddings/LSP, **when** `repo_map op=refresh` executa, **then** retorna modo degradado útil e `Refused=false`.
- **Given** `.env`/binário/artefato gerado, **when** o mapa é gerado, **then** esses arquivos não aparecem com conteúdo sensível.
- **Given** repo muito grande, **when** o mapa excede o orçamento, **then** ranking trunca itens menos relevantes e informa truncamento.

## 7. Task Plan

1. Inventariar `WorkspaceIndexService`, LSP e contributors; definir contrato interno `RepoOrientationMap`.
2. Implementar coleta determinística de arquivos importantes e símbolos via fontes existentes.
3. Implementar cache incremental + invalidação.
4. Implementar ranking/truncamento por orçamento.
5. Implementar contributor + config feature flag.
6. Implementar `repo_map` builtin, permissões e registry.
7. Testes unit/integration + telemetria sanitizada.
8. Validar build, testes focados, drift guards e coverage.

## 8. Organization Guardrails

- Branch dedicada; nunca commit/push direto em `main`.
- Não alterar `.github/workflows/`.
- Não baixar coverage baselines.
- Sem secrets em logs/mapas.
- Docs/comentários/test names em pt-BR; código/commits em inglês.
- Não introduzir tree-sitter pesado nesta entrega.

## 9. Definition of Done

- [ ] SPEC aprovada pelo usuário antes da implementação.
- [ ] Implementação em branch dedicada.
- [ ] Testes NUnit verdes, incluindo edge cases de cache/fallback/budget.
- [ ] `dotnet build -c Release` verde.
- [ ] Drift guards aplicáveis verdes.
- [ ] Coverage gate não regride.
- [ ] PR aberto para `main` com template do repo.

## Delivered

- PR #812 merged; implementation and regression tests are in `main`.

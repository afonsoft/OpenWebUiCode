# SPEC-20261128-model-prompt-variants — adaptação de system prompt por modelo

## 0. Metadata

- **Feature**: `model-prompt-variants`
- **Type**: `Feature` / `Refactor`
- **Stack**: .NET 10 / ASP.NET Core / LLM providers
- **Repository**: `afonsoft/OpenWebUiCode`
- **Branch de implementação futura**: `feature/Devin-20261128-model-prompt-variants`
- **Ticket**: `[A DEFINIR]`
- **Status**: `Completed`

## 1. User Story

Como usuário alternando entre modelos/famílias de LLM, quero que o agente adapte instruções de ferramentas, verbosidade, formato de edição e cautelas ao modelo escolhido, para que cada provider use suas forças sem herdar instruções inadequadas de outro.

Problema atual: o OpenWebUiCode compõe um prompt modular eficiente para cache, mas é majoritariamente único. OpenCode e Codex mantêm prompts diferentes por família/modelo; Cursor também adapta prompts por modelo segundo documentação/análises públicas. Modelos diferem em parallel tool use, edição, seguimento de formato, contexto e verbosidade.

## 2. Scope

### In scope

- Camada de `ModelPromptProfile` resolvida por provider/modelo/família.
- Perfis pequenos e composicionais, não duplicação do prompt inteiro.
- Blocos variantes: tool-use style, parallel calls, edit/patch strategy, verbosity/final answer, code conventions, caution/destructive commands, planejamento.
- Seleção determinística por configuração explícita + heurística de model id; fallback para perfil default.
- Instrumentação/logging estruturado indicando perfil aplicado, sem expor prompt completo.
- Compatibilidade com prompt cache: blocos variantes ficam em contributor estático quando possível; nunca misturar dados dinâmicos.
- Evals comparando default x variante antes de rollout broad (depende de `SPEC-20261128-agent-evals` para medida completa).

### Out of scope

- Copiar prompts proprietários de Claude/Cursor/Antigravity.
- Criar dezenas de prompts divergentes de manutenção alta.
- Alterar preços/roteamento/model chains.
- UI completa de edição de prompts por usuário nesta fase.

## 3. Technical Context

Arquivos para ler:

- `src/OpenWebUI.Api/Completions/ChatPipeline.cs`
- `src/OpenWebUI.Api/Completions/prompts/*.md`
- `src/OpenWebUI.Api/Completions/Contributors/*.cs`
- resolução de provider/model em `ProviderService` e model chains
- `docs/specs/` SPECs de prompt cache, prompt modules, advisors e fusion
- exemplos open-source em `/home/ubuntu/repos/opencode/packages/opencode/src/session/prompt/` e `/home/ubuntu/repos/codex-cli/codex-rs/core/*prompt*.md`

Arquivos prováveis:

- `src/OpenWebUI.Api/Completions/ModelPromptProfile*.cs`
- novos módulos embutidos por família em `src/OpenWebUI.Api/Completions/prompts/models/`
- testes de composição/cache/perfis

## 4. Requirements

- **RF-001**: resolver perfil por chave explícita (`OpenWebUI:PromptProfile`), depois por provider/modelo/família, com fallback default.
- **RF-002**: perfis devem ser pequenos blocos versionados e revisáveis, compostos no máximo uma vez por mensagem de sistema.
- **RF-003**: não duplicar regras de segurança core; safety/autonomy/untrusted input permanecem compartilhados.
- **RF-004**: blocos variantes devem ser compatíveis com static/dynamic prompt cache e não conter dados específicos do usuário/chat.
- **RF-005**: registrar `prompt_profile` em logs/telemetria/run metadata sem expor secrets/prompt completo.
- **RF-006**: configuração deve permitir desativar variants globalmente ou por provider.
- **RF-007**: pelo menos dois perfis iniciais distintos devem existir — um para modelos com strong tool-use/parallel e um fallback conservador — sem afirmações não verificadas sobre provedores fechados.
- **RF-008**: testes devem validar seleção, fallback, cache boundary, override e ausência de regressão no prompt default.
- **RF-009**: rollout inicial deve ser opt-in/feature-flag até evals demonstrarem melhoria.
- **RF-010**: documentação deve explicar que perfis são inspirados em padrões públicos, não cópia de prompts proprietários.

## 5. API Contract

Sem endpoint obrigatório. Contrato interno:

```csharp
public sealed record ModelPromptProfile(
    string Id,
    string DisplayName,
    string? Provider,
    string? ModelPattern,
    int Priority,
    IReadOnlyList<string> Modules);
```

Resolução:

```csharp
ModelPromptProfile Resolve(string? provider, string? model, IConfiguration config);
```

## 6. Acceptance Criteria

- **Given** configuração explícita de perfil, **when** uma run inicia, **then** esse perfil tem precedência sobre heurística.
- **Given** provider/modelo sem match, **when** resolve perfil, **then** aplica fallback default conservador.
- **Given** prompt composto com variant, **when** contributors são separados, **then** static prefix não inclui dados dinâmicos de chat/usuário.
- **Given** variants desativadas, **when** run inicia, **then** composição permanece byte-equivalente ao comportamento anterior salvo metadata.
- **Given** dois perfis possíveis, **when** prioridades conflitam, **then** seleção é determinística e testada.
- **Given** eval baseline disponível, **when** uma variante é ligada, **then** é possível comparar antes/depois por cenário.

## 7. Task Plan

1. Mapear composição atual de prompt/cache e pontos de resolução provider/model.
2. Definir contrato `ModelPromptProfile` e ordem de precedência.
3. Extrair blocos variantes mínimos do prompt compartilhado.
4. Implementar resolução/feature flag/metadata.
5. Criar perfis iniciais conservadores com módulos embutidos.
6. Testes de composição, fallback, cache e override.
7. Integrar evals quando `agent-evals` existir; rollout opt-in.
8. Documentar governança de variantes.

## 8. Organization Guardrails

- Não copiar system prompts proprietários verbatim.
- Não degradar prompt cache global.
- Não alterar workflows nem baselines.
- Não ligar broad rollout sem evals comparativos.
- Implementação apenas após aprovação da SPEC.

## 9. Definition of Done

- [ ] SPEC aprovada.
- [x] Perfis compostos sem duplicar safety core.
- [ ] Testes verdes de seleção/cache/fallback.
- [x] Feature flag default controlada/documentada.
- [x] Plano de medição por evals descrito no PR.
- [ ] Build/testes/drift/coverage verdes.
- [ ] PR para `main` com template.

## Delivered

- PR #815 merged; implementation and regression tests are in `main`.

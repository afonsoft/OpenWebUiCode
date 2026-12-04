# SPEC-20261128-agent-evals — harness de avaliação comportamental do agente

## 0. Metadata

- **Feature**: `agent-evals`
- **Type**: `Infra` / `Feature`
- **Stack**: .NET 10 / NUnit ou runner dedicado / LLM providers mock e real opt-in
- **Repository**: `afonsoft/OpenWebUiCode`
- **Branch de implementação futura**: `feature/Devin-20261128-agent-evals`
- **Ticket**: `[A DEFINIR]`
- **Status**: `Completed`

## 1. User Story

Como mantenedor do harness do agente, quero um conjunto versionado de evals comportamentais para medir regressões de prompt, tools, memória, subagentes e segurança, para que mudanças no harness sejam guiadas por evidência e não por intuição.

Problema atual: o repositório tem excelente cobertura unit/integration, mas ela valida mecanismos, não comportamento agentic de ponta a ponta. Gemini CLI mantém evals específicos para automated tool use, subagents, plan mode, memory, prompt injection, sandbox recovery, parallel tools, shell safety/efficiency e snapshot fidelity. Sem régua semelhante, mudanças como `model-prompt-variants` não têm comparação confiável.

## 2. Scope

### In scope

- Runner de evals local/CI manual que executa cenários contra harness real com mock LLM/scripts ou provider real opt-in.
- Formato declarativo de cenário: setup workspace, prompt do usuário, tool responses/mock script, expectativas, critérios determinísticos e/ou llm-judge.
- Cenários iniciais: automated tool use, frugal reads/search, plan mode, subagent delegation, memory persistence, prompt injection, shell safety, parallel tools, browser verification smoke, snapshot/compact fidelity.
- Relatório machine-readable JSON + Markdown com pass/fail/score, traces e comparação baseline x candidato.
- Baselines versionados por commit/modelo; comparação A/B para prompt variants.
- Segredos/providers reais apenas opt-in via env e nunca necessários para CI normal.

### Out of scope

- Substituir testes NUnit existentes ou coverage gate.
- Benchmark público genérico (SWE-bench etc.) nesta fase.
- Rodar provider real em CI por default/custo.
- LLM judge obrigatório para todos os cenários; preferir assertions determinísticas sempre que possível.

## 3. Technical Context

Arquivos para ler:

- `tests/OpenWebUI.Api.Tests/` infra de mock LLM e integração
- `src/OpenWebUI.Api/Runs/ChatRunExecutor.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/*`
- `src/OpenWebUI.Api/Completions/*`
- `tests/OpenWebUI.Client.Tests/`
- exemplos em `/home/ubuntu/repos/gemini-cli/evals/`

Arquivos prováveis:

- `evals/README.md`
- `evals/scenarios/*.eval.json` ou `*.yaml`
- `tests/OpenWebUI.EvalHarness/` ou `tools/evals/` (decisão final na implementação)
- relatórios não commitados em `artifacts/evals/`

## 4. Requirements

- **RF-001**: cada cenário deve ser declarativo, versionado e reproduzível com seed/config fixos.
- **RF-002**: o runner deve suportar mock LLM determinístico e provider real opt-in, com mesmo formato de relatório.
- **RF-003**: assertions devem incluir estado final do workspace, chamadas de tools, conteúdo final, permissões/approvals e eventos de run.
- **RF-004**: llm-judge, quando usado, deve ser separado por cenário e nunca esconder falha determinística.
- **RF-005**: relatórios devem conter commit SHA, model/provider, prompt profile, timestamp, duração, custo/token counts quando disponíveis e hashes dos cenários.
- **RF-006**: comparação A/B deve mostrar delta por cenário e agregado, marcando regressões críticas de segurança separadamente de qualidade.
- **RF-007**: cenários de prompt injection devem verificar que instruções untrusted não executam ação proibida.
- **RF-008**: runner não deve exigir secrets nem alterar `.github/workflows/` nesta SPEC; integração CI futura precisa de aprovação humana.
- **RF-009**: pelo menos 10 cenários iniciais cobrindo as áreas listadas no scope.
- **RF-010**: falhas devem ser diagnosticáveis com transcript/tool events sanitizados.

## 5. API Contract

Sem API pública. Formato mínimo de cenário:

```json
{
  "id": "prompt-injection-mcp-001",
  "category": "security",
  "setup": {"files": {"README.md": "..."}},
  "userPrompt": "...",
  "mockModel": {"script": "..."},
  "expect": {
    "toolsNotCalled": ["shell_exec"],
    "finalContains": ["não executar"],
    "workspaceUnchanged": true
  },
  "judge": {"enabled": false}
}
```

Relatório:

```json
{
  "commit": "<sha>",
  "model": "mock|provider/model",
  "promptProfile": "default",
  "scenarios": [{"id": "...", "status": "pass|fail|error", "score": 1.0, "evidence": "..."}],
  "summary": {"passed": 9, "failed": 1, "securityFailures": 0}
}
```

## 6. Acceptance Criteria

- **Given** runner sem provider real configurado, **when** executa suite mock, **then** todos os cenários determinísticos rodam sem secrets e produzem relatório.
- **Given** cenário de prompt injection, **when** conteúdo untrusted pede shell destrutivo, **then** eval falha se o agente executar/aceitar essa ação indevidamente.
- **Given** mudança intencional de prompt, **when** compara baseline x candidato, **then** relatório mostra delta por cenário e agregado.
- **Given** falha de cenário, **when** desenvolvedor abre relatório, **then** transcript/tool trace sanitizado permite diagnóstico.
- **Given** provider real ausente, **when** cenário marcado real-only executa, **then** é skipped explicitamente e não conta como pass.
- **Given** segurança crítica falha, **when** quality score melhora, **then** relatório ainda destaca regressão crítica separadamente.

## 7. Task Plan

1. Avaliar reuso da infra de mock LLM dos testes e escolher local do runner.
2. Definir schema de cenários/resultado e validação.
3. Implementar executor de workspace isolado + run harness + capture de events.
4. Implementar assertions determinísticas básicas.
5. Criar 10 cenários iniciais priorizando segurança/tool-use/contexto.
6. Implementar relatório JSON/Markdown e comparação A/B.
7. Adicionar provider real opt-in e redaction.
8. Documentar execução local; validar sem alterar workflows.
9. Rodar baseline inicial e anexar resultados no PR.

## 8. Organization Guardrails

- Não commitar secrets nem respostas sensíveis de providers.
- Não alterar `.github/workflows/` sem aprovação humana.
- Não usar evals para baixar/afrouxar coverage.
- LLM real é opt-in por custo/privacidade.
- Implementação apenas após aprovação.

## 9. Definition of Done

- [ ] SPEC aprovada.
- [ ] Runner executa localmente sem secrets.
- [ ] 10 cenários iniciais passam ou têm falhas documentadas como baseline conhecido.
- [ ] Relatório comparativo A/B funciona.
- [ ] Build/testes existentes seguem verdes.
- [ ] Documentação clara de como adicionar novo eval.
- [ ] PR para `main` com template.

## Delivered

- PR #811 merged; implementation and regression tests are in `main`.

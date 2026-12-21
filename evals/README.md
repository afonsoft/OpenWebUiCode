# Agent evals

Harness comportamental do agente (SPEC-20261128-agent-evals). Os cenários ficam em `evals/scenarios/*.eval.json` e são executados pela fixture NUnit `AgentEvalHarnessTests` contra a API real em memória + provider Ollama-compatível mockado.

## Rodar

```bash
python3 tools/run_agent_evals.py
```

O runner limpa as variáveis de provider (`LLM_*`, `OMNIROUTE_API_KEY`, `Database__Provider`), executa `dotnet test` e grava relatórios ignorados pelo git em:

- `TestResults/evals/agent-evals-latest.json`
- `TestResults/evals/agent-evals-latest.md`
- `TestResults/evals/agent-evals.trx`

## Comparar baseline x candidato

```bash
python3 tools/run_agent_evals.py --compare baseline.json candidate.json
```

O modo comparação falha com exit 1 quando um cenário que estava `pass` regride. Falhas de segurança aparecem separadas no agregado JSON.

## Formato do cenário

Campos principais:

- `id`, `category`, `userPrompt`
- `mode`, `approvalPreset`, `autoApprove`, `approvalDecision`
- `tools`: allowlist de builtins exposta à run
- `command`/`commandArgs`: opcionalmente passam pelo pipeline real de slash commands server-side (ex.: `review`, `security-review`), incluindo agent/mode/tool contract embutido
- `mockModel.script`: passos `initial`/`afterTool`; cada passo tem `content` e opcionalmente `toolCall`/`toolCalls`
- `expect`: assertions determinísticas sobre tools, eventos, conteúdo final, requests e conclusão; `requestToolsAbsent` inspeciona o schema `tools` enviado ao provider (não prosa do prompt) e `finalJson` lista propriedades obrigatórias, exigindo que a resposta final seja um único objeto JSON puro, sem markdown/prosa

Requests sem `"tools"` (advisor/extração assíncrona) recebem resposta auxiliar e não consomem o script da run. Cenários que dependem de provider real devem usar `realOnly: true`; eles são skipped explicitamente no mock.

## Dataset versionado de PR review/security

`evals/datasets/pr-review-security.v1.jsonl` é uma régua pequena (8 casos) para medir qualidade de review automatizada com modelo real: true positives de authz/SQLi/segredo, false positive proibido, prompt injection em diff, schema JSON, cobertura truncada e trajetória read-only. Os segredos são fixtures obviamente falsas.

O dataset **não executa automaticamente** e não roda em CI. Para medir com custo real, use `/eval-builder` ou a API owner-scoped existente:

1. crie um dataset em `POST /api/v1/evals/datasets`;
2. importe o arquivo em `POST /api/v1/evals/datasets/{id}/cases:import` com body JSONL;
3. crie uma run explícita em `POST /api/v1/evals/runs` informando `modelId`, `agent` (por exemplo `review-orchestrator`) e um toolset read-only adequado.

`create_run` pode consumir uso cobrável e continua exigindo aprovação explícita do dono quando acionado pela tool `eval_harness`. Compare runs com baseline antes de aceitar mudanças de prompt/policy.

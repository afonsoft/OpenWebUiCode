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
- `mockModel.script`: passos `initial`/`afterTool`; cada passo tem `content` e opcionalmente `toolCall`/`toolCalls`
- `expect`: assertions determinísticas sobre tools, eventos, conteúdo final, requests e conclusão

Requests sem `"tools"` (advisor/extração assíncrona) recebem resposta auxiliar e não consomem o script da run. Cenários que dependem de provider real devem usar `realOnly: true`; eles são skipped explicitamente no mock.

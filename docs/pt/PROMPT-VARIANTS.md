# Variantes de system prompt por modelo

> 🇺🇸 [English version](../en/PROMPT-VARIANTS.md)

`SPEC-20261128-model-prompt-variants` introduz perfis pequenos e composicionais para adaptar o estilo de execução do agente por família/modelo. Eles são inspirados em padrões públicos de harnesses open-source e documentação de ferramentas de coding agents; **não copiam prompts proprietários verbatim**.

## Governança

- O núcleo de segurança (`identity`, task tracking, autonomia por risco e `untrusted_input`) permanece compartilhado e não é duplicado nos perfis.
- Perfis contêm apenas orientação estática de estilo: tool use, paralelismo, edição, verificação e verbosidade. Nunca incluem dados de usuário, chat ou workspace.
- O bloco é `Static` no boundary de prompt cache porque depende somente de configuração/modelo.
- O rollout é opt-in: `OpenWebUI:PromptVariants:Enabled=false` por padrão. Quando desligado, o contribuidor não emite nenhuma seção.
- Override explícito: `OpenWebUI:PromptProfile=strong-tools|conservative`.
- Disable por provider: `OpenWebUI:PromptVariants:DisabledProviders=openai;azure`.
- Logs estruturados registram apenas `prompt_profile` e modelo efetivo, nunca o prompt completo.

## Perfis iniciais

| Perfil | Uso | Conteúdo |
| --- | --- | --- |
| `strong-tools` | heurística para modelos com tool-use forte | parallel read-only calls, edits verificáveis, resposta concisa |
| `conservative` | fallback geral | uma tool por vez, menor mudança segura, verificação estreita |

## Medição

Antes de ligar broad rollout, comparar baseline e variante com o harness de `SPEC-20261128-agent-evals`: cenários de orientação de repo, edição, recuperação de erro, browser verification e artifact review. Critério mínimo: nenhuma regressão de segurança/seguidor de formato e melhoria mensurável em sucesso ou passos/tokens.

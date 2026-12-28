# System prompt variants by model

> 🇧🇷 [Versão em português](../pt/PROMPT-VARIANTS.md)

`SPEC-20261128-model-prompt-variants` introduces small, compositional profiles to adapt the agent's execution style by model family/model. They are inspired by public patterns from open-source harnesses and coding-agent tool documentation; **they do not copy proprietary prompts verbatim**.

## Governance

- The security core (`identity`, task tracking, risk autonomy and `untrusted_input`) remains shared and is not duplicated in profiles.
- Profiles contain only static style guidance: tool use, parallelism, editing, verification and verbosity. They never include user, chat or workspace data.
- The block is `Static` at the prompt-cache boundary because it depends only on configuration/model.
- Rollout is opt-in: `OpenWebUI:PromptVariants:Enabled=false` by default. When disabled, the contributor emits no section.
- Explicit override: `OpenWebUI:PromptProfile=strong-tools|conservative`.
- Per-provider disable: `OpenWebUI:PromptVariants:DisabledProviders=openai;azure`.
- Structured logs record only `prompt_profile` and the effective model, never the full prompt.

## Initial profiles

| Profile | Use | Content |
| --- | --- | --- |
| `strong-tools` | heuristic for models with strong tool use | parallel read-only calls, verifiable edits, concise response |
| `conservative` | general fallback | one tool at a time, smallest safe change, narrow verification |

## Measurement

Before enabling broad rollout, compare baseline and variant with the harness from `SPEC-20261128-agent-evals`: repo orientation, editing, error recovery, browser verification and artifact review scenarios. Minimum criterion: no security/format-following regression and measurable improvement in success or steps/tokens.

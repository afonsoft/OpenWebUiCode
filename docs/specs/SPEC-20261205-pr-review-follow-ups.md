# SPEC-20261205-pr-review-follow-ups

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `pr-review-follow-ups` |
| Type | `Security` / `Bugfix` / `Quality` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `fix/Devin-20261205-pr-review-follow-ups` |
| Ticket | `pr-review-analysis-20261205` |
| Status | `Completed` |

## 1. User Story

**As a** usuário do OpenWebUiCode
**I want** que os achados válidos deixados por bots de review nos últimos PRs sejam corrigidos ou explicitamente mitigados
**So that** o agente de codificação não acumule vulnerabilidades, perda de estado e falhas operacionais já identificadas.

## 2. Scope

**In scope:** correção dos 30 achados verificados como PENDENTE no relatório `.claude/memory/qa-pr-analysis-20261205.md`, agrupados em eval kernel, debug DAP, shell persistente e qualidade de testes.

**Out of scope:** reabrir/alterar PRs já mergeados; corrigir os 2 achados já ATENDIDOS de SCM (#847); implementar redesign arquitetural maior que o necessário para cada mitigação; findings SonarQube (nenhum encontrado).

## 3. Technical Context

Áreas principais: `src/OpenWebUI.Infrastructure/ChatTools/DebugSessionService.cs`, `src/OpenWebUI.Infrastructure/ChatTools/Tools/DebugSessionBuiltinTool.cs`, `src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs`, `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs`, `src/OpenWebUI.Infrastructure/ChatTools/EvalKernelService.cs`, `src/OpenWebUI.Api/Runs/PersonaDispatchService.cs` e testes NUnit correspondentes.

## 4. Requirements

### RF-001: Diagnosticar falhas de cleanup do eval kernel
- **Type:** Security/Quality
- **Description:** Agrupar os 11 alertas CodeQL de empty catch do PR #856 e substituir blocos vazios por tratamento best-effort observável (log/telemetria ou justificativa implementada sem suprimir o diagnóstico), sem alterar a semântica de cleanup.
- **Evidence:** [PR #856 comment](https://github.com/afonsoft/OpenWebUiCode/pull/856#discussion_r4809347757) — `src/OpenWebUI.Infrastructure/ChatTools/EvalKernelService.cs:355`; [PR #856 comment](https://github.com/afonsoft/OpenWebUiCode/pull/856#discussion_r4809347820) — `src/OpenWebUI.Infrastructure/ChatTools/EvalKernelService.cs:477`; [PR #856 comment](https://github.com/afonsoft/OpenWebUiCode/pull/856#discussion_r4809347866) — `src/OpenWebUI.Infrastructure/ChatTools/EvalKernelService.cs:478`; [PR #856 comment](https://github.com/afonsoft/OpenWebUiCode/pull/856#discussion_r4809347912) — `src/OpenWebUI.Infrastructure/ChatTools/EvalKernelService.cs:479`; [PR #856 comment](https://github.com/afonsoft/OpenWebUiCode/pull/856#discussion_r4809347958) — `src/OpenWebUI.Infrastructure/ChatTools/EvalKernelService.cs:497`; [PR #856 comment](https://github.com/afonsoft/OpenWebUiCode/pull/856#discussion_r4809347998) — `src/OpenWebUI.Infrastructure/ChatTools/EvalKernelService.cs:498`; [PR #856 comment](https://github.com/afonsoft/OpenWebUiCode/pull/856#discussion_r4809348045) — `src/OpenWebUI.Infrastructure/ChatTools/EvalKernelService.cs:513`; [PR #856 comment](https://github.com/afonsoft/OpenWebUiCode/pull/856#discussion_r4809348091) — `src/OpenWebUI.Infrastructure/ChatTools/EvalKernelService.cs:514`; [PR #856 comment](https://github.com/afonsoft/OpenWebUiCode/pull/856#discussion_r4809348134) — `src/OpenWebUI.Infrastructure/ChatTools/EvalKernelService.cs:515`; [PR #856 comment](https://github.com/afonsoft/OpenWebUiCode/pull/856#discussion_r4809348183) — `src/OpenWebUI.Infrastructure/ChatTools/EvalKernelService.cs:516`; [PR #856 comment](https://github.com/afonsoft/OpenWebUiCode/pull/856#discussion_r4809348222) — `tests/OpenWebUI.Api.Tests/EvalKernelTests.cs:30`

### RF-002: Remover assignment inútil em teste de worktree
- **Type:** Quality
- **Description:** Substituir a variável `repo` não usada por discard no teste `WorktreeDiff_RunComMudancas_MostraStatEPatch`, preservando os casos em que `repo` é realmente usado.
- **Evidence:** [PR #849 comment](https://github.com/afonsoft/OpenWebUiCode/pull/849#discussion_r4807750720) — `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs:2819`

### RF-003: Tornar resultados de debug visíveis ao agente
- **Type:** Bugfix
- **Description:** Incluir os dados relevantes de `data`/payload no texto retornado ao modelo ou serializar o resultado estruturado no canal que o modelo consome.
- **Evidence:** [PR #843 comment](https://github.com/afonsoft/OpenWebUiCode/pull/843#discussion_r4805284644) — `src/OpenWebUI.Infrastructure/ChatTools/Tools/DebugSessionBuiltinTool.cs:422`

### RF-004: Permitir breakpoints antes da primeira execução
- **Type:** Bugfix
- **Description:** Reordenar o handshake DAP ou expor uma fase explícita de configuração para que `setBreakpoints` ocorra antes de `configurationDone`.
- **Evidence:** [PR #843 comment](https://github.com/afonsoft/OpenWebUiCode/pull/843#discussion_r4805284855) — `src/OpenWebUI.Infrastructure/ChatTools/DebugSessionService.cs:284`

### RF-005: Limpar adapter quando a inicialização é cancelada
- **Type:** Bugfix
- **Description:** Garantir `StopAsync`/dispose do adapter quando cancellation ocorre durante launch, initialize ou configurationDone.
- **Evidence:** [PR #843 comment](https://github.com/afonsoft/OpenWebUiCode/pull/843#discussion_r4805285053) — `src/OpenWebUI.Infrastructure/ChatTools/DebugSessionService.cs:67`

### RF-006: Implementar cursor incremental de output do debuggee
- **Type:** Bugfix
- **Description:** Fazer `output` consumir/avance sobre stdout/stderr acumulados, sem repetir sempre o mesmo prefixo e preservando limites/truncamento.
- **Evidence:** [PR #843 comment](https://github.com/afonsoft/OpenWebUiCode/pull/843#discussion_r4805285214) — `src/OpenWebUI.Infrastructure/ChatTools/Tools/DebugSessionBuiltinTool.cs:101`

### RF-007: Corrigir estado após continue sem evento `continued`
- **Type:** Bugfix
- **Description:** Após resposta bem-sucedida de `continue`, invalidar frame/estado de pausa localmente ou reconciliar com o estado do adapter.
- **Evidence:** [PR #843 comment](https://github.com/afonsoft/OpenWebUiCode/pull/843#discussion_r4805285394) — `src/OpenWebUI.Infrastructure/ChatTools/Tools/DebugSessionBuiltinTool.cs:402`

### RF-008: Respeitar `threadId` em stack e controles
- **Type:** Bugfix
- **Description:** Passar `threadId` dos argumentos para stack/continue/pause/step e validar consistência com a sessão.
- **Evidence:** [PR #843 comment](https://github.com/afonsoft/OpenWebUiCode/pull/843#discussion_r4805285635) — `src/OpenWebUI.Infrastructure/ChatTools/Tools/DebugSessionBuiltinTool.cs:105`

### RF-009: Mascarar erros no payload estruturado
- **Type:** Security
- **Description:** Aplicar `SecretScrubber` também a `outcome.Error` antes de serializar o payload/evento estruturado.
- **Evidence:** [PR #843 comment](https://github.com/afonsoft/OpenWebUiCode/pull/843#discussion_r4805285768) — `src/OpenWebUI.Infrastructure/ChatTools/Tools/DebugSessionBuiltinTool.cs:420`

### RF-010: Isolar ambiente de adapters de debug
- **Type:** Security
- **Description:** Não herdar credenciais/ambiente do servidor por padrão; construir env allowlisted para adapters plain e sandboxed.
- **Evidence:** [PR #843 comment](https://github.com/afonsoft/OpenWebUiCode/pull/843#discussion_r4805285906) — `src/OpenWebUI.Infrastructure/ChatTools/Tools/DebugSessionBuiltinTool.cs:146`

### RF-011: Evitar eviction cross-user de sessões de debug
- **Type:** Security
- **Description:** Ao aplicar o cap global, nunca descartar sessão de outro usuário antes das sessões do próprio usuário; idealmente aplicar cap por usuário e global seguro.
- **Evidence:** [PR #843 comment](https://github.com/afonsoft/OpenWebUiCode/pull/843#discussion_r4805286059) — `src/OpenWebUI.Infrastructure/ChatTools/DebugSessionService.cs:157`

### RF-012: Revisar tools Exec no guardrail basic
- **Type:** Security
- **Description:** Incluir `debug_session` e demais tools equivalentes de execução (`eval_kernel`, `scm_loop`) na política de guardrail básico ou documentar/implementar exceção aprovada.
- **Evidence:** [PR #843 comment](https://github.com/afonsoft/OpenWebUiCode/pull/843#discussion_r4805286308) — `src/OpenWebUI.Api/Program.cs:254`

### RF-013: Invalidar/scrub segredos removidos em shells persistentes
- **Type:** Security
- **Description:** Ao detectar mudança na env/secrets, reiniciar a sessão ou manter histórico seguro de scrub que não preserve segredos removidos no processo.
- **Evidence:** [PR #840 comment](https://github.com/afonsoft/OpenWebUiCode/pull/840#discussion_r4803286872) — `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs:182`

### RF-014: Aplicar controles Git no cwd efetivo da sessão
- **Type:** Security
- **Description:** Rastrear o cwd persistente ou executar prechecks no diretório resolvido do comando, não apenas no workspace inicial.
- **Evidence:** [PR #840 comment](https://github.com/afonsoft/OpenWebUiCode/pull/840#discussion_r4803287175) — `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs:182`

### RF-015: Corrigir `/dev/null` no sandbox de shell persistente
- **Type:** Bugfix
- **Description:** Montar um `/dev` mínimo ou `/dev/null` no bwrap, ou remover/adaptar o redirection conforme o ambiente.
- **Evidence:** [PR #840 comment](https://github.com/afonsoft/OpenWebUiCode/pull/840#discussion_r4803287366) — `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs:318`

### RF-016: Impedir que erro de sintaxe destrua a sessão
- **Type:** Bugfix
- **Description:** Executar validação/execução em subshell ou wrapper que preserve o shell pai após syntax error em `eval`.
- **Evidence:** [PR #840 comment](https://github.com/afonsoft/OpenWebUiCode/pull/840#discussion_r4803287593) — `src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs:524`

### RF-017: Isolar o protocolo de conclusão do estado do usuário
- **Type:** Bugfix
- **Description:** Usar nomes reservados improváveis e `command printf`/mecanismo imune a funções/variáveis do usuário.
- **Evidence:** [PR #840 comment](https://github.com/afonsoft/OpenWebUiCode/pull/840#discussion_r4803287865) — `src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs:527`

### RF-018: Preservar diagnósticos iniciais em saídas grandes
- **Type:** Bugfix
- **Description:** Definir política de truncamento head+tail ou preservar o início antes de descartar buffer excedente.
- **Evidence:** [PR #840 comment](https://github.com/afonsoft/OpenWebUiCode/pull/840#discussion_r4803288180) — `src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs:446`

### RF-019: Não evictar sessão shell ocupada
- **Type:** Bugfix
- **Description:** Evitar escolher como vítima sessões com comando em execução ou marcar `LastUsed`/busy no início da execução.
- **Evidence:** [PR #840 comment](https://github.com/afonsoft/OpenWebUiCode/pull/840#discussion_r4803288470) — `src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs:177`

### RF-020: Mascarar sudo_password em trace/output
- **Type:** Security
- **Description:** Incluir `sudoPassword` nos valores scrubbed e evitar eco do comando de autenticação quando xtrace estiver ativo.
- **Evidence:** [PR #840 comment](https://github.com/afonsoft/OpenWebUiCode/pull/840#discussion_r4803288734) — `src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs:517`

## 5. API Contract

Sem endpoints HTTP novos. Mudanças devem preservar os contratos atuais de tools e DAP; qualquer campo novo em payloads deve ser aditivo e scrubbed.

## 6. Acceptance Criteria

- Cada RF possui pelo menos um teste NUnit de regressão que falha antes e passa depois.
- Para achados de segurança, testes demonstram que segredos não aparecem em texto, payload estruturado, ambiente do processo ou eviction cross-user.
- Para shell persistente, testes exercitam cwd persistente, erro de sintaxe, shadowing de `rc`/`printf`, sessão ocupada no cap, saída grande e sandbox quando disponível.
- Para DAP, testes com adapter fake cobrem handshake/cancelamento, breakpoints iniciais, threadId, cursor de output e continue sem evento.
- CodeQL deixa de reportar os empty catches e o useless assignment sem supressões injustificadas.
- Build Release e suíte `OpenWebUI.Api.Tests` passam; cobertura não regride.

## 7. Verification Plan

1. Implementar em fatias: qualidade eval/testes → shell persistente → DAP → guardrails.
2. Rodar testes focados por fatia, depois `dotnet build -c Release` e regressão `dotnet test tests/OpenWebUI.Api.Tests`.
3. Re-verificar os comentários/treads contra o diff final e atualizar `.claude/memory/qa-pr-analysis-20261205.md`.

## 8. Implementation Result

- Fase qualidade/eval mergeada em #860.
- Fase shell persistente mergeada em #861.
- Fase debug DAP/guardrails mergeada em #862.
- Relatório `.claude/memory/qa-pr-analysis-20261205.md` atualizado com os 30 achados reclassificados como ATENDIDO.

## 9. Notes

Os dois achados de SCM do PR #847 foram verificados como ATENDIDO pelos PRs #849/#850 e não fazem parte deste SPEC. Nenhum finding SonarQube foi encontrado; não houve hand-off para `/sonarqube-autofix`.

# SPEC-20261205-persistent-eval-kernel

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `persistent-eval-kernel` |
| Type | `Feature` |
| Stack | `.NET` |
| Repository | `afonsoft/OpenWebUiCode` |
| Branch | `feature/Devin-20261205-persistent-eval-kernel` |
| Ticket | `[sem Issue — usuário aprovou implementação direta em sequência]` |
| Status | `In implementation` |

## 1. User Story

**As a** usuário do agente de codificação
**I want** que o interpretador de código preserve estado entre chamadas e possa consultar tools permitidas do agente
**So that** o agente execute experimentos iterativos, parse/verificação e automação local sem reescrever setup em cada snippet.

**Problem context:**
A comparação aprovada em 2026-12-05 identificou kernels persistentes do oh-my-pi e Code Mode experimental do opencode como salto de capacidade. O `code_interpreter` atual do OpenWebUiCode grava um snippet temporário e executa `python3`/`node` one-shot; variáveis, imports e artefatos em memória não sobrevivem entre chamadas. Isso limita análises iterativas e incentiva scripts grandes e frágeis.

## 2. Scope

**In scope:**
- Novo serviço de kernel persistente Python por escopo de run/chat/workdir.
- Protocolo NDJSON interno com execução sequencial, stdout/stderr capturados e erro estruturado.
- Nova built-in `eval_kernel` ou extensão compatível do `code_interpreter` com actions/parâmetros para executar, resetar e inspecionar estado.
- Timeout por célula, cancelamento com kill da árvore, truncamento/scrubbing e cleanup de processos.
- Bridge controlada v1: função Python `tool(name, args)` capaz de chamar uma allowlist pequena de tools read-only do agente.
- Auditoria estruturada das chamadas bridge e bloqueio de tools mutáveis/exec por default.
- Testes NUnit com processo Python real.

**Out of scope:**
- Kernel JavaScript/Node persistente nesta v1.
- Execução paralela de células no mesmo kernel.
- Bridge para tools mutáveis/exec ou providers LLM.
- UI visual de notebook.
- Instalação dinâmica de pacotes (`%pip`) ou persistência de kernel depois do fim da run/chat.
- Sandbox containerizado novo; v1 reutiliza guardrails locais existentes.

## 3. Technical Context

**Where the change happens:** `OpenWebUI.Infrastructure/ChatTools`, `OpenWebUI.Infrastructure/ChatTools/Tools`, registro DI em `OpenWebUI.Api/Program.cs` e testes em `tests/OpenWebUI.Api.Tests`.

**Files to read before implementing:**
- `.specs/SPEC-20261205-persistent-eval-kernel.md`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/CodeInterpreterBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/PersistentShellService.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/ChatProcessRunner.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolRegistry.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/SecretScrubber.cs`
- `src/OpenWebUI.Infrastructure/Services/ToolExecutor.cs`
- `tests/OpenWebUI.Api.Tests/PersistentShellTests.cs`
- `tests/OpenWebUI.Api.Tests/BuiltinToolsTests.cs`

**Files to create or modify:**
```text
src/OpenWebUI.Infrastructure/ChatTools/EvalKernelService.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/EvalKernelBuiltinTool.cs
src/OpenWebUI.Infrastructure/ChatTools/Tools/CodeInterpreterBuiltinTool.cs
src/OpenWebUI.Api/Program.cs
tests/OpenWebUI.Api.Tests/EvalKernelTests.cs
```

## 4. Requirements

### RF-001: Kernel Python persistente
- **Description:** células Python executam num processo persistente com namespace preservado.
- **Input → Output:** `eval(action="run",code,timeout_seconds?)` retorna `{kernelId,status,stdout,stderr,error?,durationMs,reset?}`.
- **Rules:** variáveis/imports definidos numa célula ficam disponíveis na seguinte; escopo mínimo por run+workdir; kernels não vazam entre usuários/workspaces; processo usa cwd do workspace.

### RF-002: Reset e ciclo de vida
- **Description:** o agente pode resetar estado explicitamente e o serviço limpa processos ociosos.
- **Input → Output:** `action="reset"` reinicia namespace/processo e retorna novo estado; `action="status"` informa vivo/idle/cells executadas.
- **Rules:** reset não apaga arquivos do workspace; dispose/prune mata processo e filhos; falha fatal do kernel marca estado dead e a próxima run explícita pode recriar.

### RF-003: Protocolo e captura
- **Description:** comunicação host↔kernel usa protocolo NDJSON interno robusto.
- **Rules:** código vai serializado (base64 ou JSON string segura); stdout/stderr são capturados separadamente mesmo quando o código imprime; exceções retornam tipo/mensagem/traceback truncado; linhas de protocolo inválidas não derrubam a API.

### RF-004: Timeout, cancelamento e limites
- **Description:** célula não pode travar a aplicação nem sobreviver ao cancelamento da run.
- **Rules:** timeout default 60s/teto 300s; timeout mata o kernel e reporta `timedOut=true`; cancelamento externo mata o processo antes de propagar; stdout+stderr têm cap explícito e marcador de truncamento; segredos conhecidos são scrubbed.

### RF-005: Bridge controlada para tools read-only
- **Description:** código Python pode chamar `tool(name,args)` para consultar tools read-only permitidas.
- **Input → Output:** chamada retorna JSON com `{text,result,refused}` ou erro estruturado.
- **Rules:** allowlist inicial somente leitura, no máximo `file_read`, `file_list`, `file_glob`, `code_search`, `lsp_diagnostics` quando disponíveis; qualquer outra tool é recusada antes da execução; bridge nunca chama `eval_kernel`/`code_interpreter` recursivamente; cada chamada registra contador e duração no resultado da célula.
- **Rules:** a bridge usa o mesmo `BuiltinToolContext` da run, respeitando workspace jail, refs, external access e permissions; aprovações interativas não são suportadas dentro da célula — tools que exigiriam aprovação são recusadas por default.

### RF-006: Segurança e compatibilidade
- **Description:** o kernel é execução arbitrária e deve seguir os guardrails atuais.
- **Rules:** tier `Exec`; integra com sandbox/approval policy quando configurado; não grava secrets em disco; protocolo/logs não incluem ambiente completo; API antiga `code_interpreter` continua funcionando para compatibilidade, podendo delegar ou apontar para a nova tool sem breaking change.

## 5. API Contract

Não expõe endpoints HTTP novos. A interface é a built-in tool `eval_kernel` consumida pelo agente. Contrato de parâmetros v1:

```json
{
  "action": "run|reset|status",
  "code": "python source",
  "timeout_seconds": 60
}
```

## 6. Acceptance Criteria

- [ ] **Given** uma célula que define variável/import **when** a próxima célula usa esse estado **then** execução conclui sem redefinir setup.
- [ ] **Given** kernels em runs/workdirs diferentes **when** mesmo nome de variável é usado **then** estados não se misturam.
- [ ] **Given** código que imprime stdout e stderr **when** executa **then** ambos aparecem separados no resultado.
- [ ] **Given** exceção Python **when** executa **then** resultado traz tipo/mensagem e kernel continua utilizável.
- [ ] **Given** `reset` **when** chamado **then** variáveis anteriores não existem mais.
- [ ] **Given** loop infinito **when** timeout expira **then** processo morre, `timedOut=true` é retornado e nenhum processo filho permanece.
- [ ] **Given** cancelamento externo da run **when** célula está executando **then** processo é morto antes da propagação do cancelamento.
- [ ] **Given** `tool("file_read",...)` para arquivo do workspace **when** permitido **then** Python recebe o conteúdo/resultado estruturado.
- [ ] **Given** tool fora da allowlist ou mutável **when** chamada via bridge **then** é recusada e a célula recebe erro estruturado.
- [ ] **Given** chamada recursiva de `eval_kernel` pela bridge **when** tentada **then** é recusada.
- [ ] **Given** saída grande **when** executa **then** é truncada com marcador honesto e sem estourar memória da API.
- [ ] **Given** compatibilidade **when** `code_interpreter` existente é chamado **then** comportamento one-shot atual permanece ou migra sem quebrar contrato anunciado.

## 7. Task Plan

- [ ] **T1 — Red tests:** criar testes de persistência, reset, erro, timeout, cancelamento e bridge allowlist.
- [ ] **T2 — Kernel service:** implementar processo Python supervisor e protocolo NDJSON.
- [ ] **T3 — Lifecycle:** adicionar registry por escopo, reset/status/dispose e cleanup.
- [ ] **T4 — Tool:** implementar `eval_kernel`, schema, tier, payload e DI.
- [ ] **T5 — Bridge:** implementar `tool()` Python com allowlist e execução no contexto da run.
- [ ] **T6 — Security/validation:** timeout/cancel/scrub/sandbox, testes focados, build Release e regressão ampla.
- [ ] **T7 — PR:** abrir PR dedicado, revisar, corrigir e mergear.

**Validation:** unit/integration tests; quality gate sem reduzir cobertura.

## 8. Organization Guardrails

- Nunca commitar direto em `main`; PR dedicado por SPEC.
- Não alterar workflows do GitHub nem commitar secrets.
- Não desabilitar sandbox/approval/secret scrubbing.
- Não permitir bridge mutável/exec na v1.
- Não instalar dependências Python novas no host para a v1.
- Sem expandir escopo; mudanças relevantes exigem atualizar a SPEC primeiro.

## 9. Definition of Done

- [ ] Requisitos implementados.
- [ ] Critérios cobertos por testes.
- [ ] Edge cases tratados.
- [ ] Build/testes locais verdes.
- [ ] Guardrails respeitados.
- [ ] Sem PII/tokens em logs.

## Open Questions / Pending Ambiguity

- Nenhuma. Direção e prioridade aprovadas pelo usuário na comparação de coding agents em 2026-12-05.

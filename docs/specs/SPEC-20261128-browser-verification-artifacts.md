# SPEC-20261128-browser-verification-artifacts — verificação browser auditável

## 0. Metadata

- **Feature**: `browser-verification-artifacts`
- **Type**: `Feature`
- **Stack**: .NET 10 / ASP.NET Core / Playwright / Blazor WASM
- **Repository**: `afonsoft/OpenWebUiCode`
- **Branch de implementação futura**: `feature/Devin-20261128-browser-verification-artifacts`
- **Ticket**: `[A DEFINIR]`
- **Status**: `Completed`

## 1. User Story

Como usuário que pede alterações de UI, quero que o agente verifique o app no browser e entregue evidência auditável — console, rede, screenshots, assertions e gravação/trace — para que eu confie no resultado sem rever manualmente todo o fluxo.

Problema atual: `browser_navigate/observe/act/screenshot` permite interação, mas não existe um artifact first-class de verificação com console/network failures, assertions e reprodução. Antigravity documenta browser verification com console/network/screenshots/recording; Devin usa evidência de testes gravada como parte central da revisão.

## 2. Scope

### In scope

- Nova capacidade `browser_verify` orientada a cenários: abrir URL, executar ações, validar assertions e produzir relatório.
- Captura de console errors/warnings, failed network requests, status HTTP, screenshots e trace Playwright.
- Gravação de vídeo quando suportado pela sessão Playwright, com opt-in/retention limitado.
- Assertions declarativas: selector visível/texto, ausência de erro de console, ausência de falha de rede, URL final, elemento contém valor.
- Artifact persistido por run em workspace/host com relatório Markdown/JSON e links relativos para evidências.
- Tool read/exec conforme risco: navegação/verify de localhost read-like; ações destrutivas continuam seguindo permissões existentes.
- Redação de headers/cookies/tokens em network artifacts.

### Out of scope

- Test runner E2E completo estilo Playwright Test com fixtures próprias.
- Testar apps externos autenticados por default sem consentimento.
- Armazenamento permanente ilimitado de vídeos/traces.
- UI de artifact review completa (coberta por `SPEC-20261128-artifact-review-loop`).

## 3. Technical Context

Arquivos para ler:

- `src/OpenWebUI.Infrastructure/ChatTools/Tools/Browser*BuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Browser/BrowserSessionService.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/BuiltinToolRegistry.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/PermissionRuleset.cs`
- `src/OpenWebUI.Api/Runs/RunEventWriter.cs`
- `src/OpenWebUI.Client/Services/ToolActivityMap.cs`
- endpoints/files existentes de artifacts/generated files, se aplicável

Arquivos prováveis:

- `src/OpenWebUI.Infrastructure/ChatTools/Browser/BrowserVerificationService.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/BrowserVerifyBuiltinTool.cs`
- modelo de artifact/result em Infrastructure/Application
- testes `tests/OpenWebUI.Api.Tests/BrowserVerificationTests.cs`

## 4. Requirements

- **RF-001**: `browser_verify` deve aceitar `url`, lista de `steps` e lista de `assertions` com timeout total e por passo.
- **RF-002**: cada execução deve produzir relatório JSON com status `passed|failed|error`, steps, assertion results, console entries e network failures sanitizados.
- **RF-003**: screenshots devem ser capturados em falha e opcionalmente ao final de cenário passed.
- **RF-004**: trace Playwright deve ser salvo quando disponível; vídeo é opt-in e limitado por tamanho/duração.
- **RF-005**: artifacts devem ficar associados ao `chatId/runId` e ter caminho estável para revisão posterior.
- **RF-006**: cookies, authorization headers, API keys e query params sensíveis devem ser redigidos antes de persistir.
- **RF-007**: falha de assertion não deve derrubar a run; retorna `Refused=false` com resultado `failed` e evidências.
- **RF-008**: a tool deve respeitar budget de ações e política de domínio/network do sandbox/browser existente.
- **RF-009**: `ToolActivityMap` e locales devem receber atividade legível (`Verificando no browser…`).
- **RF-010**: testes devem cobrir pass/fail, console/network capture, redaction, timeout, trace/video desativado e isolamento entre chats.

## 5. API Contract

Contrato da tool:

```json
{
  "url": "http://localhost:3000",
  "steps": [
    {"act": "click", "selector": "#save"},
    {"act": "fill", "selector": "#name", "value": "abc"}
  ],
  "assertions": [
    {"type": "no_console_errors"},
    {"type": "no_failed_network"},
    {"type": "visible", "selector": "#success"},
    {"type": "text", "selector": "#status", "contains": "salvo"}
  ],
  "record": {"trace": true, "video": false, "screenshot": true}
}
```

Resultado estruturado:

```json
{
  "status": "passed|failed|error",
  "artifact": {"report": "browser-verifications/<run>/<id>.json", "markdown": "...", "trace": "...", "video": "...", "screenshots": ["..."]},
  "summary": {"steps": 2, "assertions": 4, "consoleErrors": 0, "networkFailures": 0}
}
```

## 6. Acceptance Criteria

- **Given** app local com botão funcional, **when** `browser_verify` executa steps/assertions, **then** retorna `passed` e artifact com screenshot/relatório.
- **Given** erro JS no console, **when** assertion `no_console_errors` executa, **then** status é `failed` e o erro sanitizado aparece no relatório.
- **Given** request 500, **when** `no_failed_network` executa, **then** status é `failed` com URL/método/status sanitizados.
- **Given** timeout de passo, **when** o browser trava, **then** status é `error`, a run continua e a sessão browser é recuperável/fechada.
- **Given** headers com token, **when** artifact é gravado, **then** valores sensíveis estão redigidos.
- **Given** dois chats simultâneos, **when** ambos verificam, **then** artifacts não se sobrescrevem.

## 7. Task Plan

1. Definir contratos de verification report/artifact e política de redaction.
2. Instrumentar `BrowserSessionService` para capturar console/network/trace/screenshots.
3. Implementar assertions e executor de steps reutilizando `browser_act`.
4. Implementar persistência/retention associada a run/chat.
5. Registrar `browser_verify`, permissões, ToolActivityMap e i18n.
6. Testes unit/integration com app HTTP local controlado.
7. Validar build/testes/coverage/drift guards.

## 8. Organization Guardrails

- Não contornar sandbox/políticas de rede.
- Não persistir cookies/tokens em claro.
- Não alterar workflows do GitHub nem baixar baselines.
- Vídeo/trace devem ser opt-in e com limite de retenção.
- Implementação apenas após aprovação da SPEC.

## 9. Definition of Done

- [ ] SPEC aprovada.
- [ ] Implementação em branch dedicada.
- [ ] Testes verdes para pass/fail/redaction/isolamento.
- [ ] Evidência manual ou automatizada em app local documentada no PR.
- [ ] Build/testes/drift/coverage verdes.
- [ ] PR para `main` com template do repo.

## Delivered

- PR #813 merged; implementation and regression tests are in `main`.

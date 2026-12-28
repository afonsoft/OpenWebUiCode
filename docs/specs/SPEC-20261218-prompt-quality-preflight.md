# SPEC-20261218-prompt-quality-preflight

## 0. Metadata

| Field | Value |
| --- | --- |
| Feature | `prompt-quality-preflight` |
| Type | Feature / Frontend UX |
| Stack | .NET 10 / Blazor WASM |
| Repository | afonsoft/OpenWebUiCode |
| Branch | `devin/1797602400-prompt-quality-preflight` |
| Ticket | não criado — implementação direta aprovada pelo usuário na sessão |
| Status | Done |

## 1. User Story

**As a** usuário escrevendo um pedido vago no composer
**I want** uma sugestão curta e não bloqueante de estrutura antes do envio
**So that** eu melhore objetivo, contexto, validação e restrições sem que o sistema me obrigue a preencher um formulário ou atrase o envio.

## 2. Scope

**In scope:**

- Heurística client-side determinística para detectar pedidos curtos/imperativos provavelmente vagos.
- Hint visual no composer com ação para aplicar uma estrutura curta preservando o texto original como objetivo.
- Dismiss por texto editado: fechar o hint não o reexibe para o mesmo texto inalterado.
- Preferência local do usuário (`webui.chat.prompt_preflight`), default on, configurável na seção Composer das Settings.
- Nenhum bloqueio/interceptação de envio: Enter/botão enviam o texto exatamente como digitado, mesmo com o hint visível.
- Testes unitários/componentes e documentação EN/PT.

**Out of scope:**

- Sugestão gerada por LLM, scoring server-side, telemetria ou novo endpoint.
- Bloqueio de envio, wizard obrigatório, formulário multi-campo ou validação de completude.
- Alteração de workflows `.github/workflows/`, schema/migrations ou backend.
- `/fewer-permission-prompts`, `/goal` real, Ship/Steward.

## 3. Technical Context

**Where the change happens:**

- `src/OpenWebUI.Client/Services/PromptQualityPreflight.cs` — heurística pura e compartilhável.
- `src/OpenWebUI.Client/Components/ChatView.razor` — renderização do hint, ações apply/dismiss e preferência local.
- `src/OpenWebUI.Client/Components/SettingsModal.razor` — toggle Composer.
- `src/OpenWebUI.Client/wwwroot/i18n/*.json` — textos localizados nos 8 locales.
- `tests/OpenWebUI.Client.Tests/` — testes da heurística e do componente.
- `docs/en/AGENT-FEATURES.md`, `docs/pt/RECURSOS-AGENTE.md` — documentação.

## 4. Requirements

### RF-001: Detecção determinística de pedido vago

- Avalia apenas texto do composer no client; nenhum conteúdo sai para servidor extra.
- Sugere somente para texto curto (faixa delimitada), em uma linha, sem comando slash inicial e sem evidência concreta suficiente.
- Evidência concreta inclui path/extensão técnica, URL, número/identificador, erro/stack/exception, referência a teste/build/CI ou marcadores de estrutura já presentes.
- A heurística reconhece verbos imperativos genéricos em pt-BR/en no início (`corrija`, `arrume`, `implemente`, `melhore`, `faça`, `fix`, `implement`, `improve`, etc.) e não usa LLM nem regex catastrófica.
- Texto com newline, pedido longo/detalhado ou vazio nunca dispara.

### RF-002: Hint não bloqueante no composer

- O hint aparece próximo ao composer com `role=status`, texto breve e botões acessíveis para aplicar a estrutura ou dispensar.
- “Aplicar estrutura” substitui o conteúdo por um template curto localizado, preservando o texto original no campo/linha de objetivo.
- “Dispensar” oculta o hint; enquanto o texto permanecer exatamente igual, ele não reaparece. Editar o texto reavalia.
- Enviar a mensagem limpa o estado do hint e nunca aplica o template implicitamente.
- O hint não interfere em slash commands, `/ask`, `/btw`, `/loop`, plan mode, anexos ou mentions.

### RF-003: Preferência local do usuário

- `webui.chat.prompt_preflight` em localStorage controla o recurso; ausência significa habilitado.
- Settings → Composer exibe toggle localizado; desligar oculta imediatamente hints futuros.
- Falha de localStorage deixa o recurso no default habilitado, sem derrubar o composer/settings.

### RF-004: Estrutura curta e localização

- Template contém somente seis linhas curtas: objetivo, arquivos/componentes, referência/erro, validação, restrições/não fazer e entregável.
- Textos visíveis e labels acessíveis existem nos 8 locales com paridade validada pelo drift guard.
- Não há `string.Format` direto; interpolação segue `L.T(key, ("name", value))`.

### RF-005: Documentação

- Docs EN/PT explicam que a feature é heurística client-side, default on, não bloqueante, não usa LLM e pode ser desligada nas Settings.

## 5. API Contract

Nenhum endpoint/contrato externo novo. Preferência apenas em localStorage do browser.

## 6. Acceptance Criteria

- [x] **Given** `corrija o bug` no composer, **when** o usuário digita, **then** o hint aparece sem bloquear o textarea.
- [x] **Given** `corrija NullReferenceException em src/Auth.cs` ou texto multilinha/detalhado, **when** digitado, **then** o hint não aparece.
- [x] **Given** hint visível, **when** clicar em aplicar estrutura, **then** o composer recebe o template localizado com o texto original em “objetivo”.
- [x] **Given** hint visível, **when** clicar em dispensar sem editar, **then** ele não reaparece para o mesmo texto.
- [x] **Given** hint visível, **when** pressionar Enter, **then** a mensagem enviada é exatamente o texto digitado e o hint não altera o payload.
- [x] **Given** preferência local desligada, **when** digitar pedido vago, **then** nenhum hint aparece.

## 7. Task Plan

- [x] **T1 — SPEC/heurística red:** SPEC aprovada e testes da heurística determinística.
- [x] **T2 — Heurística green:** implementar `PromptQualityPreflight`.
- [x] **T3 — Componente red:** testes de hint, template, dismiss, preferência off e envio inalterado.
- [x] **T4 — Componente/settings green:** integrar ChatView, toggle e i18n nos 8 locales.
- [x] **T5 — Docs/validação:** docs EN/PT, build/testes, Tailwind/drift guards e PR.
- [x] **T6 — CI/review/pós-merge:** corrigir findings e verificar CI final.

## 8. Organization Guardrails

- Nunca commit direto em `main`; usar a branch do metadata.
- Não modificar `.github/workflows/` nesta fatia.
- Nunca commitar secrets, `.env`, `webui.db` ou bases SQLite.
- Não usar `--no-verify` ou `--force` sem aprovação explícita.
- Não adicionar suppressions/`NOSONAR`/`ExcludeFromCodeCoverage`.
- Mudanças seguem TDD estrito: teste falhando antes de produção.
- Classes novas em `.razor` exigem regeneração de `tailwind.css`.

## 9. Definition of Done

- [x] RF-001…RF-005 implementados.
- [x] Testes novos/adaptados verdes localmente e no CI.
- [x] Build Release sem warnings.
- [x] Docs EN/PT atualizadas.
- [x] Drift guards aplicáveis verdes, incluindo CSS/a11y/i18n.
- [x] Qodana/security/Devin Review sem findings abertos ou com findings triados.
- [x] CI pós-merge da `main` verificado verde.
- [x] SPEC movida para `docs/specs/` com Status `Done` e seção `Delivered` em PR de bookkeeping posterior.

## Delivered

- Entrega/decisão registrada na `main` pelo PR #926 (`f854d602`): preflight determinístico/client-side para prompts vagos, hint acessível, template localizado, toggle em Settings e documentação EN/PT.
- Bookkeeping reconciliado em 2026-12-21: SPEC movida de `.specs/` para `docs/specs/` e marcada como `Done`; nenhum código adicional foi alterado neste arquivamento.

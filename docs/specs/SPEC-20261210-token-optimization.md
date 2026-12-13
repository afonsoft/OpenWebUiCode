# SPEC-20261210-token-optimization

## 0. Metadados

- **Feature**: `token-optimization`
- **Tipo**: `Feature`
- **Stack**: .NET 10, ASP.NET Core Minimal APIs, Blazor WebAssembly, Docker, shell
- **Repositório**: `afonsoft/OpenWebUiCode`
- **Branch**: `feature/devin-20261210-token-optimization`
- **Ticket**: N/A
- **Status**: Done
- **Origem**: pedido direto do usuário para validar Dockerfile/install.sh, integrar RTK/Caveman como padrão e criar toggle administrativo.

## 1. User Story

Como administrador do OpenWebUiCode, quero que o agente use ferramentas de otimização de tokens por padrão, para reduzir o volume de saída de comandos enviado ao LLM sem quebrar a execução, e quero poder ligar/desligar essas otimizações no menu administrativo.

## 2. Escopo

### Dentro do escopo

- Instalar RTK (`rtk-ai/rtk`, edição OSS/Apache) e Caveman (`@caveman-ai/cli`) na imagem Docker.
- Criar script versionado `scripts/install-token-optimizers.sh` reutilizável pelo Dockerfile e por instalações manuais.
- Integrar RTK no `shell_exec` via `rtk rewrite -- <command>` depois do gate de risco/aprovação e antes de executar.
- Integrar Caveman como compressor fail-open de saídas grandes de shell via `caveman tools shrink` lendo stdin.
- Preservar recuperação byte-exata através do handle `caveman retrieve <handle>` quando emitido pelo Caveman.
- Adicionar configuração administrativa persistida: master `enabled` e flags granulares `rtk`/`caveman`.
- Adicionar toggles no menu Admin → Configurações → Features.
- Injetar instrução curta no system prompt quando a otimização estiver ativa.
- Documentar variáveis de ambiente no `.env.exemplo`.
- Testes unitários/integração para config, fallback, rewrite e compressão.

### Fora do escopo

- Roteamento automático de providers para proxies RTK/Caveman.
- Compressão de catálogos MCP/OpenAI (`caveman-shrink`) nesta fase.
- Instalação de RTK Pipelines/BUSL; usa-se `RTK_EDITION=oss`.
- Alterações em workflows GitHub Actions.
- Ferramentas alternativas (`sqz`, `squeez`, `tok0`, `snip`) — avaliadas como sobrepostas/imaturas para este caso; arquitetura fica extensível.

## 3. Contexto técnico

### Pesquisa consolidada

- RTK exige integração custom: executar `rtk rewrite -- "<command>"`, considerar exit codes `0` e `3` com stdout não vazio como sucesso, aplicar timeout ~2s, falhar aberto para o comando original e definir `RTK_TELEMETRY_DISABLED=1`.
- Caveman: `caveman tools shrink` aceita stdin sem comando, comprime via `caveman-engine`, emite payload comprimido em stdout, estatísticas JSON em stderr e footer com handle CCR recuperável.
- Caveman falha aberto para bytes originais quando engine falha, mas o serviço .NET também deve fail-open e aceitar compressão somente quando o resultado for menor que a entrada.
- Proxy/provider compression do Caveman e `rtk llm-proxy` exigem reconfiguração de providers e ficam fora desta entrega.
- CCR persiste localmente os bytes originais necessários à recuperação (`/data/caveman-ccr.db` no Docker). Secrets injetados pelo agente são mascarados antes da compressão, mas o banco deve ser protegido como transcript do agente; o toggle Caveman desliga essa retenção adicional. O RTK também mantém analytics locais de comandos em `/data/rtk.db` no Docker e recall byte-faithful em `/data/rtk-recall.db`; ambos exigem a mesma proteção.

### Arquivos relevantes

- `Dockerfile`
- `scripts/install-token-optimizers.sh` (novo)
- `src/OpenWebUI.Infrastructure/Services/TokenOptimizationService.cs` (novo)
- `src/OpenWebUI.Infrastructure/Services/ExecutableResolver.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/CommandRiskClassifier.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/ShellExecBuiltinTool.cs`
- `src/OpenWebUI.Infrastructure/ChatTools/Tools/JobBuiltinTools.cs`
- `src/OpenWebUI.Api/Endpoints/ConfigEndpoints.cs`
- `src/OpenWebUI.Api/Completions/Contributors/SystemPromptContributors.cs`
- `src/OpenWebUI.Api/Program.cs`
- `src/OpenWebUI.Application/Contracts/ConfigContracts.cs`
- `src/OpenWebUI.Client/Services/ApiService.cs`
- `src/OpenWebUI.Client/Pages/Admin.razor`
- `.env.exemplo`
- `tests/OpenWebUI.Api.Tests/TokenOptimizationTests.cs` (novo)
- testes existentes de `ConfigEndpoints`/client conforme necessário

## 4. Requisitos

- **RF-001**: O sistema deve ter configuração persistida `tokenOptimization.enabled`, `.rtk` e `.caveman`, default `true` quando ausente.
- **RF-002**: Variáveis de ambiente/configuração `TOKEN_OPTIMIZATION_ENABLED`, `TOKEN_OPTIMIZATION_RTK` e `TOKEN_OPTIMIZATION_CAVEMAN` devem ter precedência sobre valores persistidos.
- **RF-003**: Quando master estiver desligada, nenhum otimizador executa.
- **RF-004**: Quando RTK estiver ativo e disponível, comandos `shell_exec` devem passar por `rtk rewrite` após classificação/aprovação e antes da execução. Comandos de recuperação (`caveman retrieve`, `caveman tools retrieve`, `rtk recall`) são exceção obrigatória e não passam pelo rewrite, para que o próprio RTK não comprima o conteúdo recuperado.
- **RF-005**: Rewrite RTK deve falhar aberto: binário ausente, versão incompatível, timeout, exit code inesperado ou stdout vazio mantêm o comando original.
- **RF-006**: Quando Caveman estiver ativo e disponível, saídas de shell com pelo menos 2 KiB devem ser comprimidas; falha/ausência/timeout/saída maior mantêm a saída original. Saídas de comandos `caveman retrieve`/`caveman tools retrieve` e `rtk recall` são exceção obrigatória e nunca são recomprimidas, para preservar a recuperação exata do conteúdo comprimido dentro dos limites de saída já existentes.
- **RF-007**: A execução nunca pode falhar por causa da otimização; erros dos otimizadores são ignorados fail-open.
- **RF-008**: O endpoint `GET/POST /api/v1/configs/token_optimization` deve ler/gravar a configuração; POST exige admin.
- **RF-009**: A UI Admin deve exibir checkboxes master/RTK/Caveman e salvar junto das features.
- **RF-010**: Dockerfile deve instalar as ferramentas com versões pinadas e validar presença de `rtk` e `caveman` no build.
- **RF-011**: O system prompt deve instruir recuperação/bypass quando a feature estiver ativa.
- **RF-012**: Nenhum segredo gerenciado/injetado pelo harness pode ser escrito em logs ou persistido pela compressão Caveman; ela deve ocorrer depois do scrub existente. O recall do RTK é interno ao binário e pode reter saída bruta antes do scrub em `/data/rtk-recall.db`; essa retenção fica documentada, o banco exige proteção equivalente a transcripts e o toggle RTK é o controle para desligá-la.

## 5. API Contract

### `GET /api/v1/configs/token_optimization`

Retorna a configuração efetiva (ambiente/configuração com precedência sobre kv persistido).

Resposta:

```json
{
  "enabled": true,
  "rtk": true,
  "caveman": true
}
```

### `POST /api/v1/configs/token_optimization`

Request/response:

```json
{
  "enabled": true,
  "rtk": true,
  "caveman": true
}
```

- `403` para não-admin.
- `400` quando qualquer valor booleano obrigatório estiver ausente.
- Valores booleanos obrigatórios.

## 6. Critérios de aceite

- **AC-01**: Given uma saída grande e Caveman fake que reduz bytes, When `CompressShellOutputAsync` executa, Then retorna a saída comprimida.
- **AC-02**: Given Caveman indisponível/falho ou saída comprimida maior, When compressão executa, Then retorna os bytes originais.
- **AC-03**: Given RTK fake retornando exit `0` ou `3` com stdout, When rewrite executa, Then o shell recebe o comando reescrito.
- **AC-04**: Given RTK exit `1`, `2`, timeout, stdout vazio ou binário ausente, When rewrite executa, Then o shell recebe o comando original.
- **AC-05**: Given master disabled, When shell executa, Then nem RTK nem Caveman são chamados.
- **AC-06**: Given admin autenticado, When POST configuração, Then valores persistem e GET reflete os valores.
- **AC-07**: Given usuário não-admin, When POST configuração, Then resposta é `403`.
- **AC-08**: Given build Docker, When imagem é construída, Then `rtk --version` e `caveman --version` executam.
- **AC-09**: Given UI Admin, When abrir Features, Then toggles aparecem e o save usa o endpoint novo.
- **AC-10**: Given comando foreground/background contendo `caveman retrieve`, `caveman tools retrieve` ou `rtk recall`, When a saída excede o limiar, Then ela permanece sem compressão para recuperação byte-exata do conteúdo comprimido dentro dos limites de saída já existentes.

## 7. Plano de tarefas

1. Criar testes de unidade para `TokenOptimizationService` cobrindo RF-001 a RF-007.
2. Implementar serviço, contratos e endpoint administrativo.
3. Integrar RTK/Caveman ao `ShellExecBuiltinTool`.
4. Adicionar contributor de prompt e registrar DI.
5. Adicionar toggles e métodos no client Blazor.
6. Criar script de instalação, integrar no Dockerfile e documentar env vars.
7. Rodar testes focados, build/testes amplos, drift guards e validação Docker.
8. Commit/push/PR.

## 8. Guardrails da organização

- Nunca commit/push direto em `main`.
- Não alterar `.github/workflows/`.
- Não commitar secrets ou bancos SQLite.
- Cada implementação nova acompanha testes.
- Dockerfile é alterado porque o usuário pediu explicitamente validação/integração nele.
- Código/commits em inglês; documentação/comentários/testes em pt-BR conforme convenção do repositório.

## 9. Definition of Done

- [x] Testes novos e existentes passam.
- [x] `dotnet build` passa.
- [x] Drift guards passam após mudança `.razor`.
- [x] Script passa em ShellCheck.
- [x] Dockerfile validado com build ou análise executável equivalente.
- [x] PR aberto com evidências e limitações (proxy de providers fora do escopo).

## Delivered

- PR principal: https://github.com/afonsoft/OpenWebUiCode/pull/873 (merged)

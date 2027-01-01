namespace OpenWebUI.Domain;

/// <summary>Usuário da plataforma.</summary>
public class User
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Nome de exibição.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>E-mail único usado no login.</summary>
    public string Email { get; set; } = string.Empty;

    /// <summary>Hash da senha (PBKDF2 via ASP.NET Core PasswordHasher).</summary>
    public string PasswordHash { get; set; } = string.Empty;

    /// <summary>Papel do usuário: admin, user ou pending.</summary>
    public string Role { get; set; } = "pending";

    /// <summary>URL ou data-url da imagem de perfil.</summary>
    public string? ProfileImageUrl { get; set; }

    /// <summary>Fuso horário preferido (ex.: "America/Sao_Paulo").</summary>
    public string? Timezone { get; set; }

    /// <summary>Configurações de UI do usuário, serializadas como JSON.</summary>
    public string SettingsJson { get; set; } = "{}";

    /// <summary>Permissões próprias do usuário (JSON no formato de permissões granulares);
    /// recebe os defaults no signup e faz união com as permissões dos grupos.</summary>
    public string PermissionsJson { get; set; } = "{}";

    /// <summary>Última atividade registrada (epoch seconds; atualizado no signin e na conexão do hub).</summary>
    public long? LastActiveAt { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }

    /// <summary>Chats do usuário.</summary>
    public List<Chat> Chats { get; set; } = [];
}

/// <summary>Chave de API gerada por um usuário (prefixo sk-).</summary>
public class ApiKey
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da chave.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Hash SHA-256 da chave de API (a chave em si só é exibida na criação).</summary>
    public string KeyHash { get; set; } = string.Empty;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Batalha de arena: duas respostas anônimas de modelos sorteados aguardando voto.</summary>
public class ArenaBattle
{
    /// <summary>Identificador único (GUID interno).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Usuário que disparou a batalha.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Id do modelo arena usado.</summary>
    public string ArenaModelId { get; set; } = string.Empty;

    /// <summary>Modelo real da resposta A (revelado após o voto).</summary>
    public string ModelA { get; set; } = string.Empty;

    /// <summary>Modelo real da resposta B (revelado após o voto).</summary>
    public string ModelB { get; set; } = string.Empty;

    /// <summary>Conteúdo da resposta A.</summary>
    public string ResponseA { get; set; } = string.Empty;

    /// <summary>Conteúdo da resposta B.</summary>
    public string ResponseB { get; set; } = string.Empty;

    /// <summary>Vencedor: "a", "b", "tie" ou "both_bad"; null até o voto.</summary>
    public string? Winner { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Momento do voto (epoch seconds); null até votar.</summary>
    public long? VotedAt { get; set; }
}

/// <summary>Conversa pertencente a um usuário.</summary>
public class Chat
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do chat.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Navegação para o dono.</summary>
    public User? User { get; set; }

    /// <summary>Título exibido na barra lateral.</summary>
    public string Title { get; set; } = "New Chat";

    /// <summary>Modelos selecionados, serializados como JSON.</summary>
    public string ModelsJson { get; set; } = "[]";

    /// <summary>Tags do chat, serializadas como JSON.</summary>
    public string TagsJson { get; set; } = "[]";

    /// <summary>Indica se o chat está arquivado.</summary>
    public bool Archived { get; set; }

    /// <summary>Indica se o chat está fixado no topo da lista.</summary>
    public bool Pinned { get; set; }

    /// <summary>
    /// Chat técnico/efêmero (evals, jobs internos): oculto da sidebar e
    /// excluído do MemorySyncService.
    /// </summary>
    public bool IsEphemeral { get; set; }

    /// <summary>Id da pasta que contém o chat, quando organizado em pastas.</summary>
    public string? FolderId { get; set; }

    /// <summary>
    /// Chat pai quando este chat foi criado por <c>delegate_task</c>
    /// (SPEC-20261010-runs-hierarchy); <see langword="null"/> = chat raiz.
    /// </summary>
    public string? ParentChatId { get; set; }

    /// <summary>
    /// Time do chat (SPEC-20261021-harness-seams RF-E1): id do chat raiz do
    /// time — filhos herdam no spawn via <c>delegate_task team:true</c>;
    /// a raiz aponta para si mesma. <see langword="null"/> = fora de team.
    /// </summary>
    public string? TeamId { get; set; }

    /// <summary>
    /// Papel no team: <c>leader</c> (raiz) ou <c>member</c> (delegado).
    /// </summary>
    public string? TeamRole { get; set; }

    /// <summary>Ids das tools habilitadas neste chat, serializados como JSON.</summary>
    public string ToolIdsJson { get; set; } = "[]";

    /// <summary>Id público de compartilhamento (rota /s/{shareId}), quando compartilhado.</summary>
    public string? ShareId { get; set; }

    /// <summary>
    /// Preset de permissão de tools da conversa
    /// (SPEC-20261007-chat-tool-streaming RF-004): <c>allow-readonly</c>
    /// (mutáveis negadas), <c>approve-mutations</c> (mutáveis pedem aprovação
    /// — default), <c>smart</c> (executa sem perguntar; mutações de arquivo
    /// pedem aprovação), <c>always-allow</c> (tudo executa sem perguntar),
    /// <c>autonomous</c> (SPEC-20261031-sandboxed-exec: tudo permitido
    /// dentro do sandbox bwrap — capabilities fora dele pedem aprovação;
    /// indisponível sem sandbox) ou <c>auto</c> (tiers de risco — legacy).
    /// </summary>
    public string ApprovalPreset { get; set; } = "approve-mutations";

    /// <summary>
    /// Modo do agente da conversa (SPEC-20261009-agent-modes-plan-build
    /// RF-001 + SPEC-15): <c>chat</c> (default — conversa comum, tools de
    /// workspace fora do spec anunciado), <c>plan</c> (somente leitura —
    /// tools de escrita/execução não são anunciadas e calls delas devolvem
    /// erro estruturado; o agente encerra pelo <c>plan_exit</c>, que
    /// promove a build após aprovação do dono) ou <c>build</c> (toolset
    /// completo, gate pelo preset — exige repositório vinculado; sem
    /// binding o modo efetivo resolve como <c>chat</c>).
    /// </summary>
    public string Mode { get; set; } = "chat";

    /// <summary>
    /// Revisor de run (SPEC-20261013-run-advisor RF-005): quando ligado, um
    /// modelo secundário (papel <c>advisor</c>) observa a run e injeta
    /// conselhos curtos no feed/contexto. Default do admin em
    /// <c>advisor.default</c>; gate global em <c>advisor.enabled</c>.
    /// </summary>
    public bool AdvisorEnabled { get; set; }

    /// <summary>
    /// Leaf do ramo ativo (SPEC-20261013-chat-branching RF-001): a árvore de
    /// mensagens é caminhada <c>LeafMessageId→root</c> por
    /// <see cref="ChatMessage.ParentId"/>; null = chat legado/linear — a
    /// ponta implícita é a maior <see cref="ChatMessage.Position"/>.
    /// </summary>
    public string? LeafMessageId { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }

    /// <summary>Mensagens em ordem cronológica.</summary>
    public List<ChatMessage> Messages { get; set; } = [];
}

/// <summary>Mensagem individual de um chat.</summary>
public class ChatMessage
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Chat ao qual a mensagem pertence.</summary>
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Navegação para o chat.</summary>
    public Chat? Chat { get; set; }

    /// <summary>Papel: system, user ou assistant.</summary>
    public string Role { get; set; } = "user";

    /// <summary>Conteúdo textual em Markdown.</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>Modelo que produziu a mensagem (somente assistant).</summary>
    public string? Model { get; set; }

    /// <summary>Posição da mensagem dentro do chat.</summary>
    public int Position { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long Timestamp { get; set; }

    /// <summary>Versões anteriores do conteúdo (JSON: [{content, model, timestamp}]).</summary>
    public string VersionsJson { get; set; } = "[]";

    /// <summary>
    /// Tool calls emitidas pelo modelo nesta mensagem (JSON — somente
    /// <c>assistant</c>; SPEC-20261007-chat-tool-streaming).
    /// </summary>
    public string? ToolCallsJson { get; set; }

    /// <summary>
    /// Id do tool call que originou esta mensagem (somente <c>tool</c>).
    /// </summary>
    public string? ToolCallId { get; set; }

    /// <summary>
    /// Anexos da mensagem (SPEC-20261013-chat-media-attachments RF-003):
    /// JSON de <c>ChatMessageFileModel[]</c> — só metadados
    /// (id/name/contentType/size/type), nunca path nem bytes.
    /// </summary>
    public string? FilesJson { get; set; }

    /// <summary>
    /// Mensagem anterior no ramo (SPEC-20261013-chat-branching RF-001):
    /// os nós do chat formam uma árvore; null = raiz ou dado legado — no
    /// walk do caminho, a aresta implícita legada é "mensagem com maior
    /// <see cref="Position"/> anterior" (compatibilidade sem backfill).
    /// </summary>
    public string? ParentId { get; set; }
}

/// <summary>Status possíveis de uma run desacoplada de chat.</summary>
public static class ChatRunStatus
{
    /// <summary>Na fila aguardando o dispatcher.</summary>
    public const string Queued = "queued";

    /// <summary>Em execução pelo dispatcher.</summary>
    public const string Running = "running";

    /// <summary>Finalizada com sucesso.</summary>
    public const string Completed = "completed";

    /// <summary>Finalizada com erro.</summary>
    public const string Failed = "failed";

    /// <summary>Interrompida por stop do usuário.</summary>
    public const string Stopped = "stopped";

    /// <summary>Suspensa pelo dono — retoma com resume (RF-013 chat-agent-parity).</summary>
    public const string Paused = "paused";

    /// <summary>Órfã de restart: estava queued/running quando o servidor caiu.</summary>
    public const string Interrupted = "interrupted";
}

/// <summary>
/// Run de chat desacoplada da conexão do cliente
/// (SPEC-20261007-chat-detached-runs): a resposta do assistant é gerada no
/// servidor e o cliente apenas anexa ao stream — fechar a aba não mata a run.
/// </summary>
public class ChatRun
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Chat ao qual a run pertence.</summary>
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Navegação para o chat.</summary>
    public Chat? Chat { get; set; }

    /// <summary>Dono (mesmo do chat — usado para isolamento).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Modelo pedido no envio.</summary>
    public string Model { get; set; } = string.Empty;

    /// <summary>Status atual (ver <see cref="ChatRunStatus"/>).</summary>
    public string Status { get; set; } = ChatRunStatus.Queued;

    /// <summary>Snapshot do request de completion (serializado no enqueue).</summary>
    public string RequestJson { get; set; } = string.Empty;

    /// <summary>Conteúdo parcial do assistant (checkpoint a cada iteração).</summary>
    public string? PartialContent { get; set; }

    /// <summary>Erro final, quando <see cref="ChatRunStatus.Failed"/>.</summary>
    public string? Error { get; set; }

    /// <summary>
    /// Metadados da run em JSON (SPEC-20261016-agent-steps-usage RF-004/005):
    /// <c>{"usage":{"steps":N,"promptTokens":…,"completionTokens":…,
    /// "costUsd":…,"perStep":[…]}}</c> — tokens só quando o provider reporta.
    /// </summary>
    public string? MetaJson { get; set; }

    /// <summary>
    /// Run pai quando esta run foi spawnada por <c>delegate_task</c>
    /// (SPEC-20261010-runs-hierarchy); <see langword="null"/> = run raiz.
    /// </summary>
    public string? ParentRunId { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Início da execução (epoch seconds); null enquanto ativa.</summary>
    public long? StartedAt { get; set; }

    /// <summary>Finalização (epoch seconds); null enquanto ativa.</summary>
    public long? CompletedAt { get; set; }

    /// <summary>
    /// Instância que claima a execução (SPEC-20261016-run-recovery RF-005):
    /// guid por processo — outra instância não resume run com heartbeat fresco.
    /// </summary>
    public string? OwnerInstance { get; set; }

    /// <summary>Último heartbeat de execução (epoch seconds) — RF-005.</summary>
    public long? HeartbeatAt { get; set; }
}

/// <summary>
/// Evento durável de uma run (SPEC-20261016-run-recovery RF-001) — append-only:
/// <c>step_started</c>, <c>content_delta</c> (agregado), <c>tool_call</c>,
/// <c>tool_result</c>, <c>step_finished</c>, <c>phase</c>, <c>note</c>,
/// <c>snapshot</c> (loop-state por fronteira de round, RF-002),
/// <c>output_truncation_continued</c> e <c>output_truncation_exhausted</c>. O seq é
/// monotônico por run e a reconstrução usa último snapshot + eventos
/// posteriores; nunca há update/delete.
/// </summary>
public class ChatRunEvent
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Run dona do evento.</summary>
    public string RunId { get; set; } = string.Empty;

    /// <summary>Sequência monotônica por run (1..N).</summary>
    public long Seq { get; set; }

    /// <summary>Tipo do evento (<c>snapshot</c>, <c>tool_call</c>…).</summary>
    public string Type { get; set; } = string.Empty;

    /// <summary>Payload JSON do evento (segredos já mascarados).</summary>
    public string PayloadJson { get; set; } = string.Empty;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Mensagem durável de steer/queue para uma run viva
/// (SPEC-20261010-steer-queue): <c>steer</c> é injetada na próxima fronteira
/// de rodada do tool loop; <c>queue</c> só é promovida quando a run ficaria
/// ociosa. Promovida vira mensagem <c>user</c> no chat e entra no histórico.
/// </summary>
public class ChatRunSteer
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Run alvo.</summary>
    public string RunId { get; set; } = string.Empty;

    /// <summary>Chat da run (desnormalizado pra consulta/limpeza).</summary>
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Texto do usuário.</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>Modo: <c>steer</c> (próxima fronteira) ou <c>queue</c> (ao ficar ociosa).</summary>
    public string Mode { get; set; } = "steer";

    /// <summary>Estado: <c>pending</c> ou <c>promoted</c>.</summary>
    public string Status { get; set; } = "pending";

    /// <summary>Criação (epoch seconds).</summary>
    public long Timestamp { get; set; }
}

/// <summary>
/// Snapshot persistido da lista de tarefas de uma run
/// (SPEC-20261128-task-history): cada <c>todo_write</c> grava uma linha
/// append-only — a aba Tarefas do workspace mostra o histórico por run e
/// a run seguinte do chat continua da lista anterior (padrão
/// <c>Todo.get</c> do opencode).
/// </summary>
public class ChatTaskList
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Chat ao qual a lista pertence.</summary>
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Run que publicou o snapshot.</summary>
    public string RunId { get; set; } = string.Empty;

    /// <summary>Dono (mesmo do chat — isolamento).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Diretório de trabalho base da run — histórico por workdir
    /// agrega runs de chats distintos no mesmo workspace.</summary>
    public string Workdir { get; set; } = string.Empty;

    /// <summary>Sequência monotônica do snapshot dentro da run (1..N).</summary>
    public long Seq { get; set; }

    /// <summary>Snapshot completo da lista em JSON —
    /// <c>[{id, content, status}]</c>, mesmo shape do evento SSE
    /// <c>tasks</c>.</summary>
    public string ItemsJson { get; set; } = "[]";

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>Status possíveis de um job de background de chat.</summary>
public static class ChatJobStatus
{
    /// <summary>Processo em execução.</summary>
    public const string Running = "running";

    /// <summary>Terminou com exit code 0.</summary>
    public const string Completed = "completed";

    /// <summary>Terminou com erro/exit code não-zero.</summary>
    public const string Failed = "failed";

    /// <summary>Morto pelo dono via job_kill/DELETE.</summary>
    public const string Killed = "killed";
}

/// <summary>
/// Job de background spawnado pelo chat
/// (SPEC-20261007-chat-agent-tools RF-004): um comando classificado pelo
/// gateway de risco que roda desacoplado da run — sobrevive a ela, escreve
/// stdout+stderr num arquivo próprio e é consultável via
/// <c>job_list/job_output/job_kill</c> e os endpoints REST.
/// </summary>
public class ChatJob
{
    /// <summary>Identificador único (GUID curto — aparece no transcript).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..12];

    /// <summary>Chat ao qual o job pertence — null para jobs fora de chat (ex.: test-run do IDE).</summary>
    public string? ChatId { get; set; }

    /// <summary>Dono (mesmo do chat — isolamento de leitura/kill).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Run que originou o job, quando conhecida.</summary>
    public string? RunId { get; set; }

    /// <summary>Comando executado (já validado pelo classifier).</summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>Diretório de trabalho (workspace do usuário).</summary>
    public string WorkspacePath { get; set; } = string.Empty;

    /// <summary>Status atual (ver <see cref="ChatJobStatus"/>).</summary>
    public string Status { get; set; } = ChatJobStatus.Running;

    /// <summary>PID do processo no host, quando vivo.</summary>
    public int? Pid { get; set; }

    /// <summary>Caminho do arquivo com stdout+stderr capturados.</summary>
    public string? OutputPath { get; set; }

    /// <summary>Exit code final, quando terminou.</summary>
    public int? ExitCode { get; set; }

    /// <summary>Erro de spawn/monitoramento, quando houver.</summary>
    public string? Error { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long StartedAt { get; set; }

    /// <summary>Finalização (epoch seconds); null enquanto vivo.</summary>
    public long? FinishedAt { get; set; }
}

/// <summary>
/// Subscription Web Push de um navegador
/// (SPEC-20261007-chat-notifications): endpoint do push service (FCM/Mozilla)
/// mais o material de criptografia do cliente, gravado quando o usuário opta
/// por receber aviso de run concluída com a aba fechada. O endpoint é único —
/// re-subscribe do mesmo navegador apenas rotaciona as chaves.
/// </summary>
public class ChatPushSubscription
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da subscription.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Endpoint do push service (único por navegador).</summary>
    public string Endpoint { get; set; } = string.Empty;

    /// <summary>Chave pública ECDH do cliente (base64url) para cifrar o payload.</summary>
    public string P256dh { get; set; } = string.Empty;

    /// <summary>Segredo de auth do cliente (base64url) para cifrar o payload.</summary>
    public string Auth { get; set; } = string.Empty;

    /// <summary>User-Agent do navegador (hint para ops/debug).</summary>
    public string? UserAgent { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização/renovação (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Entrada chave-valor de configuração persistida (espelha a tabela config do Open WebUI).</summary>
public class ConfigEntry
{
    /// <summary>Chave da configuração.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Valor serializado em JSON.</summary>
    public string ValueJson { get; set; } = string.Empty;

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Pasta para organizar chats na barra lateral.</summary>
public class Folder
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da pasta.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Nome exibido.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Pasta-pai, para pastas aninhadas (opcional).</summary>
    public string? ParentId { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Prompt personalizado do workspace (acionado por /comando).</summary>
public class Prompt
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do prompt.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Comando que aciona o prompt (ex.: "resumir" → /resumir).</summary>
    public string Command { get; set; } = string.Empty;

    /// <summary>Título exibido.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Texto do prompt com placeholders {{CLIPBOARD}}, {{USER:name}} etc.</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Arquivo enviado pelo usuário para uso como contexto em chats.</summary>
public class FileEntry
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do arquivo.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Nome original do arquivo.</summary>
    public string Filename { get; set; } = string.Empty;

    /// <summary>Tipo MIME reportado no upload.</summary>
    public string? ContentType { get; set; }

    /// <summary>Caminho no disco onde o binário foi gravado.</summary>
    public string StoragePath { get; set; } = string.Empty;

    /// <summary>Tamanho em bytes.</summary>
    public long Size { get; set; }

    /// <summary>Texto extraído do arquivo (somente formatos de texto suportados).</summary>
    public string? ExtractedText { get; set; }

    /// <summary>URL de origem quando o arquivo veio de process/url|youtube.</summary>
    public string? SourceUrl { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>
/// Referência nomeada (SPEC-20261018-references): diretório local ou
/// repo git que o agente lê via <c>ref://alias/path</c> e anexa via
/// menção <c>@alias</c> no composer.
/// </summary>
public class ReferenceEntry
{
    /// <summary>Identificador único (GUID interno).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da referência.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Alias curto (<c>[a-z0-9-]+</c>) — único por usuário.</summary>
    public string Alias { get; set; } = string.Empty;

    /// <summary>Origem: path absoluto de diretório local ou URL git.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Branch do clone git (null = default do remote).</summary>
    public string? Branch { get; set; }

    /// <summary>Descrição injetada no contexto quando anexada (guia de uso).</summary>
    public string? Description { get; set; }

    /// <summary>Oculta do menu @ — continua resolvível por nome.</summary>
    public bool Hidden { get; set; }

    /// <summary>Último fetch git bem-sucedido (epoch seconds) — &gt;24h re-fetch.</summary>
    public long LastFetchedAt { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Modelo personalizado do workspace: camada sobre um modelo base com system prompt e parâmetros.</summary>
public class ModelEntry
{
    /// <summary>Identificador único (GUID interno).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do modelo personalizado.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Nome público exibido no seletor de modelos.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Modelo base usado na completion (id do provedor); null em modelos arena.</summary>
    public string? BaseModelId { get; set; }

    /// <summary>Metadados do modelo em JSON (ex.: {"arena": true, "model_ids": [...]}).</summary>
    public string? MetaJson { get; set; }

    /// <summary>Access grants (user/group/* × read/write) em JSON; null = visibilidade padrão.</summary>
    public string? AccessGrantsJson { get; set; }

    /// <summary>System prompt aplicado antes das mensagens do usuário.</summary>
    public string? SystemPrompt { get; set; }

    /// <summary>Parâmetros de geração (temperature, top_p, etc.), serializados como JSON.</summary>
    public string? ParamsJson { get; set; }

    /// <summary>URL ou data-url da imagem do modelo.</summary>
    public string? ProfileImageUrl { get; set; }

    /// <summary>Sugestões de prompt exibidas em chat vazio, serializadas como JSON.</summary>
    public string? SuggestionPromptsJson { get; set; }

    /// <summary>Indica se o modelo está ativo/visível.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Memória persistente do usuário injetada no contexto dos chats.</summary>
public class MemoryEntry
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da memória.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Conteúdo lembrado (fato, preferência, contexto).</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Nota do usuário com conteúdo em Markdown.</summary>
public class Note
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da nota.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Título da nota.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Conteúdo em Markdown.</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>Grants de acesso JSON [{principal_type, principal_id, permission}].</summary>
    public string AccessGrantsJson { get; set; } = "[]";

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Avaliação (joinha) registrada em uma mensagem de assistant.</summary>
public class Feedback
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Usuário que avaliou.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Chat que contém a mensagem avaliada.</summary>
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Mensagem avaliada.</summary>
    public string MessageId { get; set; } = string.Empty;

    /// <summary>Modelo que produziu a mensagem.</summary>
    public string? ModelId { get; set; }

    /// <summary>Avaliação: 1 (positiva) ou -1 (negativa).</summary>
    public int Rating { get; set; }

    /// <summary>Motivo opcional da avaliação.</summary>
    public string? Reason { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Grupo de usuários com permissões granulares (RBAC).</summary>
public class Group
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Nome do grupo.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Descrição opcional.</summary>
    public string? Description { get; set; }

    /// <summary>Flags de permissão serializadas como JSON (workspace/sharing/chat).</summary>
    public string PermissionsJson { get; set; } = "{}";

    /// <summary>Domínios de e-mail com membership automático no signup (JSON array).</summary>
    public string AllowedDomainsJson { get; set; } = "[]";

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }

    /// <summary>Membros do grupo.</summary>
    public List<GroupMember> Members { get; set; } = [];
}

/// <summary>Vínculo usuário ↔ grupo, com papel dentro do grupo.</summary>
public class GroupMember
{
    /// <summary>Grupo do vínculo.</summary>
    public string GroupId { get; set; } = string.Empty;

    /// <summary>Grupo navegação.</summary>
    public Group? Group { get; set; }

    /// <summary>Usuário do vínculo.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Usuário navegação.</summary>
    public User? User { get; set; }

    /// <summary>Papel no grupo: "admin" (gerencia membros) ou "member".</summary>
    public string Role { get; set; } = "member";

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>Conta externa OAuth/OIDC vinculada a um usuário local.</summary>
public class OAuthAccount
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Usuário local dono da conta.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Usuário navegação.</summary>
    public User? User { get; set; }

    /// <summary>Provedor (google, github, microsoft, oidc).</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Identificador da conta no provedor (sub/id).</summary>
    public string ProviderAccountId { get; set; } = string.Empty;

    /// <summary>E-mail reportado pelo provedor.</summary>
    public string? Email { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>Coleção nomeada de arquivos para contexto RAG (aba Knowledge).</summary>
public class KnowledgeCollection
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da coleção.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Usuário navegação.</summary>
    public User? User { get; set; }

    /// <summary>Nome único por usuário.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Descrição opcional.</summary>
    public string? Description { get; set; }

    /// <summary>Grants de acesso JSON [{principal_type, principal_id, permission}].</summary>
    public string AccessGrantsJson { get; set; } = "[]";

    /// <summary>Arquivos vinculados.</summary>
    public List<KnowledgeFile> Files { get; set; } = [];

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Vínculo arquivo↔coleção de knowledge.</summary>
public class KnowledgeFile
{
    /// <summary>Identificador único do vínculo (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Coleção dona.</summary>
    public string CollectionId { get; set; } = string.Empty;

    /// <summary>Coleção navegação.</summary>
    public KnowledgeCollection? Collection { get; set; }

    /// <summary>Arquivo vinculado (FileEntry).</summary>
    public string FileId { get; set; } = string.Empty;

    /// <summary>Inclusão (epoch seconds).</summary>
    public long AddedAt { get; set; }
}

/// <summary>Trecho de texto indexado com embedding vetorial para RAG.</summary>
public class EmbeddingChunk
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Usuário dono do arquivo origem (isolamento por conta).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Arquivo origem (FileEntry).</summary>
    public string FileId { get; set; } = string.Empty;

    /// <summary>Ordem do chunk dentro do arquivo.</summary>
    public int ChunkIndex { get; set; }

    /// <summary>Texto do chunk.</summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>Vetor de embedding serializado (JSON array de floats).</summary>
    public string EmbeddingJson { get; set; } = string.Empty;

    /// <summary>
    /// Norma L2 do vetor, gravada na indexação. Chunks antigos (0) recalculam
    /// a norma em memória até a próxima reindexação.
    /// </summary>
    public double EmbeddingNorm { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}
/// <summary>Tool externa invocável pelo modelo (function calling via HTTP ou código Python).</summary>
public class Tool
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da tool — <c>null</c> em tools virtuais MCP (admin-provisionadas).</summary>
    public string? UserId { get; set; }

    /// <summary>Usuário navegação.</summary>
    public User? User { get; set; }

    /// <summary>Nome de exibição.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Descrição exibida na UI.</summary>
    public string? Description { get; set; }

    /// <summary>Spec da função no formato OpenAI {"type":"function","function":{...}}.</summary>
    public string SpecJson { get; set; } = string.Empty;

    /// <summary>Endpoint HTTP POST que executa a tool (server-side, nunca exposto).</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>
    /// Fonte Python da tool (convenção do upstream: <c>class Tools</c> com
    /// métodos públicos chamáveis). Quando preenchida, a execução roda em
    /// subprocess Python em vez de HTTP — com os privilégios do servidor.
    /// </summary>
    public string? Code { get; set; }

    /// <summary>
    /// Se a tool exige aprovação antes de executar
    /// (SPEC-20261007-chat-tool-streaming RF-003). Tools com
    /// <see cref="Code"/> Python ou URL virtual MCP são sempre tratadas como
    /// mutáveis, independente deste flag.
    /// </summary>
    public bool RequiresApproval { get; set; }

    /// <summary>Se a tool está habilitada.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Canal de conversa em grupo (múltiplos usuários, estilo chat de equipe).</summary>
public class Channel
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Nome do canal.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Descrição opcional.</summary>
    public string? Description { get; set; }

    /// <summary>Tipo do canal: "channel" (grupo) — "dm" fica para fase futura.</summary>
    public string Type { get; set; } = "channel";

    /// <summary>Usuário criador (sempre admin do canal).</summary>
    public string CreatedByUserId { get; set; } = string.Empty;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }

    /// <summary>Grants de acesso JSON [{principal_type, principal_id, permission}] (ex.: leitura pública "*").</summary>
    public string AccessGrantsJson { get; set; } = "[]";

    /// <summary>Membros do canal.</summary>
    public List<ChannelMember> Members { get; set; } = [];

    /// <summary>Mensagens do canal.</summary>
    public List<ChannelMessage> Messages { get; set; } = [];
}

/// <summary>Vínculo usuário↔canal com papel dentro do canal.</summary>
public class ChannelMember
{
    /// <summary>Canal.</summary>
    public string ChannelId { get; set; } = string.Empty;

    /// <summary>Canal navegação.</summary>
    public Channel? Channel { get; set; }

    /// <summary>Usuário membro.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Usuário navegação.</summary>
    public User? User { get; set; }

    /// <summary>Papel no canal: "admin" (gerencia membros/canal) ou "member".</summary>
    public string Role { get; set; } = "member";

    /// <summary>Última leitura (epoch seconds) — base do unread_count.</summary>
    public long LastReadAt { get; set; }

    /// <summary>Entrada (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>Mensagem de canal; autor é usuário ou modelo (UserId nulo = modelo).</summary>
public class ChannelMessage
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Canal dono da mensagem.</summary>
    public string ChannelId { get; set; } = string.Empty;

    /// <summary>Canal navegação.</summary>
    public Channel? Channel { get; set; }

    /// <summary>Usuário autor; nulo quando a mensagem é do modelo (@menção).</summary>
    public string? UserId { get; set; }

    /// <summary>Usuário navegação.</summary>
    public User? User { get; set; }

    /// <summary>Identificador do modelo autor, quando UserId é nulo.</summary>
    public string? ModelId { get; set; }

    /// <summary>Mensagem pai quando é reply de thread (nulo = mensagem raiz).</summary>
    public string? ParentId { get; set; }

    /// <summary>Mensagem fixada no canal.</summary>
    public bool IsPinned { get; set; }

    /// <summary>Conteúdo em texto/markdown.</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>Reação (emoji) de um usuário a uma mensagem de canal.</summary>
public class ChannelMessageReaction
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Mensagem alvo.</summary>
    public string ChannelMessageId { get; set; } = string.Empty;

    /// <summary>Mensagem navegação.</summary>
    public ChannelMessage? Message { get; set; }

    /// <summary>Usuário que reagiu.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Emoji (ex.: "👍", ":smile:").</summary>
    public string Emoji { get; set; } = string.Empty;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>Automação: prompt executado em um agendamento recorrente.</summary>
public class Automation
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da automação.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Navegação para o dono.</summary>
    public User? User { get; set; }

    /// <summary>Nome exibido na lista.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Prompt enviado ao modelo a cada execução.</summary>
    public string Prompt { get; set; } = string.Empty;

    /// <summary>Modelo usado na execução.</summary>
    public string ModelId { get; set; } = string.Empty;

    /// <summary>Tipo de agenda: interval, daily ou weekly.</summary>
    public string ScheduleKind { get; set; } = "interval";

    /// <summary>Intervalo em minutos quando ScheduleKind = interval (mín. 1).</summary>
    public int IntervalMinutes { get; set; } = 60;

    /// <summary>Hora do dia "HH:mm" (UTC) quando ScheduleKind = daily/weekly.</summary>
    public string? TimeOfDay { get; set; }

    /// <summary>Dia da semana 0-6 (domingo=0, UTC) quando ScheduleKind = weekly.</summary>
    public int? Weekday { get; set; }

    /// <summary>Indica se a automação está habilitada.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Tipo de ação disparada (SPEC-20261016-automation-actions):
    /// <c>prompt</c> (default) | <c>skill</c> | <c>mcp</c> | <c>reminder</c>
    /// | <c>webhook</c>.
    /// </summary>
    public string ActionKind { get; set; } = "prompt";

    /// <summary>Payload JSON da ação, validado por <see cref="ActionKind"/>.</summary>
    public string? ActionJson { get; set; }

    /// <summary>Modo de permissão da ação: <c>default</c> | <c>auto</c> | <c>bypass</c>.</summary>
    public string PermissionMode { get; set; } = "default";

    /// <summary>Chat reutilizado pelas execuções, quando configurado.</summary>
    public string? ChatId { get; set; }

    /// <summary>
    /// Fuso IANA usado por daily/weekly/cron
    /// (SPEC-20261115-scheduler-advanced RF-001); <c>interval</c> ignora.
    /// Valor inválido resolve para UTC.
    /// </summary>
    public string TimeZoneId { get; set; } = "UTC";

    /// <summary>Expressão cron (ScheduleKind = <c>cron</c>) parseada via Cronos.</summary>
    public string? CronExpression { get; set; }

    /// <summary>
    /// Preset de aprovação aplicado ao chat quando ActionKind = <c>run</c>
    /// (<c>allow-readonly</c> default; <c>approve-mutations</c>/<c>always-allow</c>
    /// opcionais).
    /// </summary>
    public string ApprovalPreset { get; set; } = "allow-readonly";

    /// <summary>Próxima execução agendada (epoch seconds, UTC).</summary>
    public long? NextRunAt { get; set; }

    /// <summary>
    /// Política de execução perdida (SPEC-20261115-scheduler-robustness):
    /// <c>skip</c> (default) executa uma única vez em atraso e marca
    /// <see cref="AutomationRun.Missed"/>; <c>run-once</c> idem — explícito.
    /// </summary>
    public string MisfirePolicy { get; set; } = "skip";

    /// <summary>
    /// Falhas consecutivas do circuit breaker (SPEC-20261115): reseta em
    /// sucesso; ao atingir o treshold configurado a automação é
    /// desabilitada e o dono notificado.
    /// </summary>
    public int ConsecutiveFailures { get; set; }

    /// <summary>
    /// Loop de sessão de chat (SPEC-20261213-loop-command): automação
    /// efêmera criada pelo comando <c>/loop</c>, vinculada a um chat —
    /// escondida da tela de Automações e com expiração por inatividade.
    /// </summary>
    public bool IsSessionLoop { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }

    /// <summary>Execuções registradas.</summary>
    public List<AutomationRun> Runs { get; set; } = [];
}

/// <summary>Execução registrada de uma automação.</summary>
public class AutomationRun
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Automação executada.</summary>
    public string AutomationId { get; set; } = string.Empty;

    /// <summary>Navegação para a automação.</summary>
    public Automation? Automation { get; set; }

    /// <summary>Resultado: ok ou failed.</summary>
    public string Status { get; set; } = "ok";

    /// <summary>Ação executada (cópia de <see cref="Automation.ActionKind"/> no disparo).</summary>
    public string ActionKind { get; set; } = "prompt";

    /// <summary>Resumo do output da ação (capado a 4KB), quando aplicável.</summary>
    public string? Output { get; set; }

    /// <summary>Mensagem de erro quando Status = failed.</summary>
    public string? Error { get; set; }

    /// <summary>Chat criado com o prompt e a resposta, quando a execução completa.</summary>
    public string? ChatId { get; set; }

    /// <summary>
    /// <see cref="ChatRun"/> enfileirada quando ActionKind = <c>run</c>
    /// (SPEC-20261115-scheduler-advanced RF-003).
    /// </summary>
    public string? RunId { get; set; }

    /// <summary>
    /// Execução atrasada (SPEC-20261115): o disparo aconteceu muito além
    /// do <see cref="Automation.NextRunAt"/> planejado (pós-downtime).
    /// </summary>
    public bool Missed { get; set; }

    /// <summary>Início da execução (epoch seconds).</summary>
    public long StartedAt { get; set; }

    /// <summary>Fim da execução (epoch seconds).</summary>
    public long FinishedAt { get; set; }
}

/// <summary>
/// Webhook de automação (SPEC-20261007-chat-agent-parity RF-021):
/// <c>POST /api/v1/hooks/{Id}</c> anônimo dispara uma run no
/// <see cref="ChatId"/> vinculado — n8n, cron, CI ou qualquer sistema
/// externo. O próprio Id (GUID) é o token da URL.
/// </summary>
public class AutomationHook
{
    /// <summary>Identificador único (GUID) — usado como token na URL do webhook.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do hook (isola dados e executa a run como ele).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Navegação para o dono.</summary>
    public User? User { get; set; }

    /// <summary>Chat que recebe a mensagem e a run disparada pelo webhook.</summary>
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Navegação para o chat vinculado.</summary>
    public Chat? Chat { get; set; }

    /// <summary>Nome exibido na lista de hooks.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Indica se o hook aceita disparos.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Último disparo aceito (epoch seconds); null se nunca disparou.</summary>
    public long? LastFiredAt { get; set; }

    /// <summary>
    /// Segredo HMAC-SHA256 plaintext legado do webhook, preservado apenas
    /// durante a migração server-only. Null = hook sem assinatura legado ou
    /// segredo já migrado para <see cref="SecretRef"/>.
    /// </summary>
    public string? Secret { get; set; }

    /// <summary>
    /// Nome do segredo server-only no vault do dono com o HMAC-SHA256 do
    /// webhook. Novas gravações usam somente esta referência; o valor nunca
    /// é persistido nesta tabela.
    /// </summary>
    public string? SecretRef { get; set; }

    /// <summary>
    /// Provider do remetente: <c>generic</c> (default), <c>github</c> ou
    /// os providers first-class <c>jira</c>/<c>linear</c>/<c>pagerduty</c>.
    /// </summary>
    public string Provider { get; set; } = "generic";

    /// <summary>
    /// Filtro de eventos aceitos (JSON array de tipos); null/vazio = todos.
    /// </summary>
    public string? EventsJson { get; set; }

    /// <summary>
    /// Template do prompt com placeholders <c>{{campo.path}}</c> resolvidos
    /// do payload JSON (máx. 4KB interpolado); null = payload cru vira prompt.
    /// </summary>
    public string? PromptTemplate { get; set; }

    /// <summary>Template builtin versionado usado quando não há override customizado.</summary>
    public string? TemplateKey { get; set; }

    /// <summary>Filtros declarativos validados por provider (JSON object path → operadores).</summary>
    public string? FiltersJson { get; set; }

    /// <summary>Repo <c>owner/name</c> a vincular no chat da run disparada.</summary>
    public string? RepoSlug { get; set; }

    /// <summary>Persona (slug/id de Skill ativa) aplicada como system do disparo.</summary>
    public string? PersonaId { get; set; }

    /// <summary>Modo do agente para a run (<c>chat</c>|<c>plan</c>|<c>build</c>).</summary>
    public string? AgentMode { get; set; }

    /// <summary>Pipeline especializado do hook; null = comportamento genérico,
    /// <c>pr-review</c> = revisão automatizada de pull requests.</summary>
    public string? Pipeline { get; set; }

    /// <summary>Modelo explícito usado por pipelines determinísticos como <c>pr-review</c>.</summary>
    public string? ModelId { get; set; }

    /// <summary>Filtro opcional de labels do PR (JSON array) para pipelines de review.</summary>
    public string? LabelsJson { get; set; }

    /// <summary>Indica se <c>pr-review</c> inclui a camada dedicada de security review.</summary>
    public bool SecurityReview { get; set; }

    /// <summary>Indica se <c>pr-review</c> publica inline review comments formais restritos a COMMENT.</summary>
    public bool InlineComments { get; set; }

    /// <summary>Cap configurado de inline comments por review; null usa o default seguro.</summary>
    public int? InlineMaxPerReview { get; set; }

    /// <summary>Cap configurado de inline comments por arquivo; null usa o default seguro.</summary>
    public int? InlineMaxPerFile { get; set; }
}

/// <summary>
/// Entrega/auditoria de um disparo de webhook
/// (SPEC-20261021-harness-seams RF-D2): uma linha por entrega aceita,
/// filtrada ou rejeitada — <see cref="DeliveryKey"/> é a chave de
/// idempotência (mesmo delivery ⇒ retorna a run original).
/// </summary>
public class AutomationHookDelivery
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Hook que recebeu a entrega.</summary>
    public string HookId { get; set; } = string.Empty;

    /// <summary>
    /// Chave de dedup do remetente (<c>X-GitHub-Delivery</c>,
    /// <c>X-Delivery-Id</c> ou chave provider-specific); null = entrega sem
    /// idempotência declarada.
    /// </summary>
    public string? DeliveryKey { get; set; }

    /// <summary>Tipo de evento (<c>X-GitHub-Event</c>/<c>X-Event-Type</c> ou metadata provider-specific).</summary>
    public string? EventType { get; set; }

    /// <summary>
    /// Chave de dedup genérica (SPEC-20261115-automation-observability
    /// RF-003): header <c>Idempotency-Key</c> do remetente ou SHA-256 do
    /// corpo cru; re-entregas iguais em 24h não criam run nova.
    /// </summary>
    public string? IdempotencyKey { get; set; }

    /// <summary>Recebimento (epoch seconds).</summary>
    public long ReceivedAt { get; set; }

    /// <summary><c>accepted</c> | <c>filtered</c> | <c>rejected</c> | <c>failed</c>.</summary>
    public string Status { get; set; } = "accepted";

    /// <summary>Run criada pelo disparo, quando aceito.</summary>
    public string? RunId { get; set; }

    /// <summary>Erro interno, quando <c>failed</c>.</summary>
    public string? Error { get; set; }

    /// <summary>Aviso de segurança (ex.: hook legado sem assinatura).</summary>
    public string? SecurityWarning { get; set; }

    /// <summary>Metadados estruturados e validados do payload (JSON), quando a pipeline os extrai.</summary>
    public string? PayloadMetaJson { get; set; }
}

/// <summary>
/// Tarefa compartilhada de um agent team
/// (SPEC-20261021-harness-seams RF-E2): coordenação durável por
/// <see cref="TeamId"/> — membros criam/claimam/concluem via
/// <c>builtin:team_task</c>.
/// </summary>
public class TeamTask
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Team (id do chat raiz).</summary>
    public string TeamId { get; set; } = string.Empty;

    /// <summary>Título da tarefa.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary><c>pending</c> | <c>in_progress</c> | <c>done</c>.</summary>
    public string Status { get; set; } = "pending";

    /// <summary>Chat membro que claimou a tarefa.</summary>
    public string? AssigneeChatId { get; set; }

    /// <summary>Chat membro que criou a tarefa.</summary>
    public string? CreatedByChatId { get; set; }

    /// <summary>Resumo do resultado ao concluir.</summary>
    public string? Result { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>
/// Combo de modelos com failover (SPEC-20261016-model-combos RF-001):
/// grupo nomeado de modelos ordenados com estratégia de resolução,
/// rate limit compartilhado e cooldown por falha reportada. Referenciado
/// como <c>combo:{Id}</c> onde um modelo é aceito.
/// </summary>
public class ModelCombo
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do combo; null = global (só admin cria).</summary>
    public string? UserId { get; set; }

    /// <summary>Nome único por dono.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Estratégia: <c>priority</c> | <c>round-robin</c> | <c>priority-round-robin</c>.</summary>
    public string Strategy { get; set; } = "priority";

    /// <summary>Teto de requisições por minuto do combo (janela deslizante); null = sem limite.</summary>
    public int? RequestsPerMinute { get; set; }

    /// <summary>Teto de tokens por minuto do combo; null = sem limite.</summary>
    public int? TokensPerMinute { get; set; }

    /// <summary>Indica se o combo aceita resoluções.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Cursor persistido do round-robin (RF-002 — "persiste em kv").</summary>
    public int RoundRobinCursor { get; set; }

    /// <summary>Itens ordenados do combo.</summary>
    public List<ModelComboItem> Items { get; set; } = [];

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Modelo participante de um <see cref="ModelCombo"/>, ordenado por <see cref="Position"/>.</summary>
public class ModelComboItem
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Combo ao qual o item pertence.</summary>
    public string ComboId { get; set; } = string.Empty;

    /// <summary>Id do modelo/provider (ex.: <c>gpt-4o</c>, <c>ollama:llama3</c>).</summary>
    public string ModelId { get; set; } = string.Empty;

    /// <summary>Ordem de prioridade dentro do combo (menor primeiro).</summary>
    public int Position { get; set; }
}

/// <summary>Banner de aviso exibido no topo do app (CRUD admin).</summary>
public class Banner
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Tipo visual: info, warning, error ou success.</summary>
    public string Type { get; set; } = "info";

    /// <summary>Título curto do aviso.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Conteúdo do aviso (texto).</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>Se o usuário pode dispensar o banner.</summary>
    public bool Dismissible { get; set; } = true;

    /// <summary>Criação (epoch seconds; usado para ordenar).</summary>
    public long Timestamp { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
}


/// <summary>Calendário do usuário (colaborativo via grants).</summary>
public class Calendar
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do calendário.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Nome.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Cor em hex (ex.: #3b82f6).</summary>
    public string? Color { get; set; }

    /// <summary>Grants de acesso JSON [{principal_type, principal_id, permission}].</summary>
    public string AccessGrantsJson { get; set; } = "[]";

    /// <summary>Eventos do calendário.</summary>
    public List<CalendarEvent> Events { get; set; } = [];

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Evento de um calendário.</summary>
public class CalendarEvent
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Calendário dono do evento.</summary>
    public string CalendarId { get; set; } = string.Empty;

    /// <summary>Navegação para o calendário.</summary>
    public Calendar? Calendar { get; set; }

    /// <summary>Título.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Início (epoch seconds).</summary>
    public long StartTs { get; set; }

    /// <summary>Fim (epoch seconds).</summary>
    public long EndTs { get; set; }

    /// <summary>Cor opcional em hex.</summary>
    public string? Color { get; set; }

    /// <summary>Notas/descrição opcional.</summary>
    public string? Notes { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Webhook de notificação: por usuário (OwnerId) ou global/admin (OwnerId nulo).</summary>
public class NotificationWebhook
{
    /// <summary>Identificador único.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do webhook; nulo = webhook global do admin.</summary>
    public string? OwnerId { get; set; }

    /// <summary>URL de destino (http/https).</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Eventos habilitados, em CSV (ex.: "user.pending,automation.failed").</summary>
    public string Events { get; set; } = string.Empty;

    /// <summary>Segredo HMAC usado para assinar payloads (nunca retornado).</summary>
    public string Secret { get; set; } = string.Empty;

    /// <summary>Se o webhook está habilitado.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Criação (unix s).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>Notificação persistida do feed in-app (sino) — mesma construção
/// de título/corpo/link do Web Push, mas navegável sem depender de push
/// (SPEC-20261009-notification-feed D3).</summary>
public class Notification
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da notificação (isolamento por usuário).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Tipo/origem do evento (ex.: run.completed, run.failed).</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Título curto exibido na lista.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Corpo/trecho da notificação (opcional).</summary>
    public string? Body { get; set; }

    /// <summary>Deep-link in-app aberto ao clicar (ex.: /c/{chatId}).</summary>
    public string? Link { get; set; }

    /// <summary>Leitura (epoch seconds); null = não lida.</summary>
    public long? ReadAt { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>Skill do workspace — conteúdo de instrução anexável a modelos custom
/// (MetaJson.skill_ids) e injetado no system prompt.</summary>
public class Skill
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da skill; <c>null</c> = global da organização (admin).</summary>
    public string? UserId { get; set; } = string.Empty;

    /// <summary>Nome de exibição.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Descrição exibida na UI.</summary>
    public string? Description { get; set; }

    /// <summary>Conteúdo markdown/instrução injetado no system prompt.</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>Tools permitidas quando a skill está ativa (CSV) —
    /// paridade Devin <c>allowed-tools</c> (SPEC-20261104): null = sem
    /// restrição; preenchido = só essas + as built-in essenciais.</summary>
    public string? AllowedTools { get; set; }

    /// <summary>Se a skill está habilitada.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Nota de conhecimento estilo Devin (SPEC-20261104-customize-hub):
/// instruções/contexto injetadas no system prompt quando <see cref="Pinned"/>
/// ou quando o <see cref="Trigger"/> casa a mensagem do usuário.
/// <see cref="UserId"/> <c>null</c> = nota global da organização (admin);
/// tombstones por usuário em <c>u:{id}:knowledge-disabled</c>.</summary>
public class KnowledgeNote
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da nota; <c>null</c> = global da organização (admin).</summary>
    public string? UserId { get; set; }

    /// <summary>Título curto — único por owner.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Descrição/palavras-chave de quando aplicar a nota
    /// (obrigatório quando <see cref="Pinned"/> é false).</summary>
    public string? Trigger { get; set; }

    /// <summary>Conteúdo markdown injetado no contexto (máx. 8000 chars).</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>Nota pinada é sempre injetada, ignorando o trigger.</summary>
    public bool Pinned { get; set; }

    /// <summary>Slug normalizado do repo (<c>owner/repo</c>) ao qual a nota
    /// se restringe; <c>null</c> preserva o comportamento global/pessoal.</summary>
    public string? RepoSlug { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Memória do agente (SPEC-20261010-agent-memory): notas duráveis
/// que o agente salva via <c>builtin:memory_save</c> e recupera via
/// <c>builtin:memory_search</c>. Escopo <c>global</c> (vale para todos os
/// chats do usuário) ou <c>repo</c> (vinculada ao slug do repo — só entra
/// no prompt de chats bound àquele repo).</summary>
public class AgentMemory
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da memória.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Escopo: <c>global</c> ou <c>repo</c>.</summary>
    public string Scope { get; set; } = "global";

    /// <summary>Slug do repo (owner/repo) quando Scope=repo; null em global.</summary>
    public string? RepoSlug { get; set; }

    /// <summary>Título curto (chave de upsert por user+scope+repo).</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Conteúdo lembrado.</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>
/// Padrão aprendido de runs observadas (SPEC-20261023-instincts-learning):
/// "quando <see cref="Trigger"/> → <see cref="Body"/>" com score de
/// confiança. Extraído pós-run pelo <c>InstinctExtractor</c>, injetado no
/// session-start como <c>&lt;learned_instincts&gt;</c> quando
/// <see cref="Status"/> <c>active</c> e
/// <see cref="Confidence"/> ≥ threshold — contexto não-revisado, nunca
/// política executável nem tool call.
/// </summary>
public class Instinct
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do instinct (isolamento de dados).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Escopo: <c>user</c> (toda sessão do usuário) ou
    /// <c>workspace</c> (só sessões bound ao repo).</summary>
    public string Scope { get; set; } = "user";

    /// <summary>Slug do repo (owner/repo) quando Scope=workspace.</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>Domínio do padrão (ex.: <c>dotnet</c>, <c>git</c>,
    /// <c>review</c>) — usado no rank/boost e no agrupamento do evolve.</summary>
    public string Domain { get; set; } = string.Empty;

    /// <summary>Quando o padrão se aplica (frase de gatilho).</summary>
    public string Trigger { get; set; } = string.Empty;

    /// <summary>O padrão em si (≤500 chars).</summary>
    public string Body { get; set; } = string.Empty;

    /// <summary>Confiança 0-1: nasce 0.5, +0.05 por hit, -0.15 por erro
    /// atribuível; cap 0.95.</summary>
    public double Confidence { get; set; } = 0.5;

    /// <summary>Ciclo de vida: <c>pending</c> (aguarda threshold/aprovação),
    /// <c>active</c>, <c>rejected</c>, <c>expired</c> (30d sem hit).</summary>
    public string Status { get; set; } = "pending";

    /// <summary>Quantas vezes o padrão foi observado/reforçado.</summary>
    public int HitCount { get; set; } = 1;

    /// <summary>Refs de origem (chat/run ids), JSON, cap 10.</summary>
    public string SourceRefs { get; set; } = "[]";

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }

    /// <summary>Último reforço/injeção (epoch seconds) — base do expurgo
    /// de 30 dias.</summary>
    public long LastSeenAt { get; set; }
}

/// <summary>Function do ecossistema de plugins — registro com manifest; a
/// execução é delegada a pipelines externos (nenhum código arbitrário roda
/// no servidor .NET).</summary>
public class Function
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da function (admin que a registrou).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Nome de exibição.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Tipo da function: filter, pipe ou action.</summary>
    public string Type { get; set; } = "filter";

    /// <summary>Manifest da function (JSON): metadados, schema de valves, etc.</summary>
    public string ManifestJson { get; set; } = "{}";

    /// <summary>Valores de valves configurados (JSON; nunca expostos com secrets).</summary>
    public string? ValvesJson { get; set; }

    /// <summary>Se a function está ativa.</summary>
    public bool Active { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Servidor de pipelines externo — hospeda pipes expostos como
/// modelos `pipeline:{id}` no seletor.</summary>
public class PipelineServer
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Nome de exibição.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>URL base do servidor (ex.: http://pipelines:9099).</summary>
    public string Url { get; set; } = string.Empty;

    /// <summary>Chave de API (Bearer) — nunca retornada pela API.</summary>
    public string? Key { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>Servidor MCP (Model Context Protocol) registrado pelo admin —
/// fonte de tools virtuais <c>mcp_...</c> descobertas via <c>tools/list</c>.</summary>
public class McpServer
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Nome de exibição.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Transporte: <c>stdio</c> (subprocess) ou <c>http</c> (streamable HTTP).</summary>
    public string Transport { get; set; } = "http";

    /// <summary>Comando a executar (transport stdio, ex.: <c>npx</c>).</summary>
    public string? Command { get; set; }

    /// <summary>Argumentos do comando em JSON array (stdio).</summary>
    public string? ArgsJson { get; set; }

    /// <summary>Nomes de variáveis de ambiente passadas ao processo em JSON array
    /// (stdio) — só os nomes são persistidos; valores lidos do ambiente no spawn.</summary>
    public string? EnvJson { get; set; }

    /// <summary>URL do endpoint MCP (transport http, streamable HTTP).</summary>
    public string? Url { get; set; }

    /// <summary>Headers HTTP extras em JSON object (http) — mascarados nas leituras.</summary>
    public string? HeadersJson { get; set; }

    /// <summary>Se o server está habilitado (tools disponíveis no function calling).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Último erro de conexão/discovery (legível, nunca exception).</summary>
    public string? LastError { get; set; }

    /// <summary>Matriz sanitizada de capacidades negociadas (JSON estrutural;
    /// nunca headers, env, instructions ou texto livre do server).</summary>
    public string? CapabilitiesJson { get; set; }

    /// <summary>
    /// Dono do servidor (SPEC-20261014-config-layers RF-002): null = global
    /// provisionado pelo admin; preenchido = servidor do usuário (credenciais
    /// e tools isoladas por dono).
    /// </summary>
    public string? UserId { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>
/// Persona de agente acionável externamente (SPEC-20261016-agent-personas-
/// channels RF-001): identidade nomeada com system prompt, modelo (ou
/// <c>combo:{id}</c>) e nível de guardrails — o mesmo agente atende no
/// chat, numa automação ou no endpoint <c>/message</c> (canal webhook).
/// </summary>
public class AgentPersona
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da persona (isolamento por usuário).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Nome de exibição.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>System prompt base injetado a cada turno.</summary>
    public string SystemPrompt { get; set; } = string.Empty;

    /// <summary>Modelo de geração — id, nome ou referência <c>combo:{id}</c>.</summary>
    public string ModelId { get; set; } = string.Empty;

    /// <summary>
    /// Nível de guardrails: <c>none</c> (todas as tools habilitadas),
    /// <c>basic</c> (sem tools de execução) ou <c>strict</c> (somente
    /// tools de leitura + instrução de confirmação no system).
    /// </summary>
    public string GuardrailLevel { get; set; } = "basic";

    /// <summary>Allowlist extra de tools (JSON array); null = conjunto do guardrail.</summary>
    public string? ToolsJson { get; set; }

    /// <summary>Se a persona atende mensagens (false → 404 no dispatch).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>
/// Sessão lógica de uma persona por canal (RF-003): o par
/// (<see cref="PersonaId"/>, <see cref="ChatKey"/>) aponta para o chat que
/// acumula os turnos daquele canal (ex.: <c>webhook:contato-42</c>).
/// </summary>
public class AgentPersonaSession
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Persona dona da sessão.</summary>
    public string PersonaId { get; set; } = string.Empty;

    /// <summary>Chave lógica do canal (default <c>"default"</c>).</summary>
    public string ChatKey { get; set; } = "default";

    /// <summary>Chat subjacente onde as mensagens/turnos persistem.</summary>
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Última atividade (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>
/// Turno auditável de uma persona (RF-004): entrada, saída e status de
/// cada mensagem de canal, capado a 200 por persona. O
/// <see cref="RunId"/> é preenchido no dispatch; <see cref="OutText"/>/
/// <see cref="Status"/> ao término da run (IChatRunNotifier).
/// </summary>
public class AgentTurn
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Persona dona do turno.</summary>
    public string PersonaId { get; set; } = string.Empty;

    /// <summary>Run que produziu a resposta.</summary>
    public string? RunId { get; set; }

    /// <summary>Chave lógica do canal de origem.</summary>
    public string ChatKey { get; set; } = "default";

    /// <summary>Canal de entrada (ex.: <c>webhook</c>).</summary>
    public string Channel { get; set; } = "webhook";

    /// <summary>Texto recebido (capado a 4KB).</summary>
    public string InText { get; set; } = string.Empty;

    /// <summary>Texto respondido ou erro (capado a 4KB).</summary>
    public string? OutText { get; set; }

    /// <summary><c>running</c> | status terminal da run.</summary>
    public string Status { get; set; } = "running";

    /// <summary>Início do turno (epoch seconds).</summary>
    public long Timestamp { get; set; }
}

/// <summary>
/// Statement de policy administrativa (SPEC-20261018-policies-admin):
/// regra de hard-deny avaliada antes de qualquer permissão de usuário.
/// <see cref="Action"/> em <c>provider.use|model.use|tool.use|integration.use</c>;
/// <see cref="Resource"/> é glob sobre o identificador concreto
/// (<c>shell:rm *</c>, <c>openai/*</c>, <c>mcp:filesystem</c>, <c>skill:name</c>).
/// </summary>
public class AdminPolicyStatement
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Ordem de avaliação — último match vence.</summary>
    public int Order { get; set; }

    /// <summary>Ação: <c>provider.use</c>, <c>model.use</c>, <c>tool.use</c> ou <c>integration.use</c>.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Glob aplicado ao recurso concreto (case-insensitive).</summary>
    public string Resource { get; set; } = string.Empty;

    /// <summary>Efeito — em v1 apenas <c>deny</c> (ausência de deny = allow).</summary>
    public string Effect { get; set; } = "deny";

    /// <summary>Nota/motivo exibida quando a regra bloqueia algo.</summary>
    public string? Note { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Snapshot versionado do contexto de trabalho de um chat
/// (SPEC-20261020-context-snapshots RF-003): itens compactáveis
/// (decisões, notas, passages, tool outputs) gravados pelas tools
/// <c>builtin_context_save</c>/<c>builtin_context_compact</c> e relidos
/// por <c>builtin_context_recovery</c>. O escopo é o chat;
/// <see cref="RepoKey"/> registra o binding de repo vigente na gravação
/// (informativo — não há consulta cross-chat por repo no v1).
/// </summary>
public class ContextSnapshot
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Chat dono do snapshot.</summary>
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Slug do repo (owner/repo, lowercase) do binding do chat; null sem binding.</summary>
    public string? RepoKey { get; set; }

    /// <summary>Versão monotônica por chat, começando em 1.</summary>
    public int Version { get; set; }

    /// <summary>Rótulo opcional dado pelo agente.</summary>
    public string? Label { get; set; }

    /// <summary>Itens serializados (RF-004): kind/title/content/score.</summary>
    public string PayloadJson { get; set; } = "[]";

    /// <summary>Estimativa de tokens do payload (ceil chars/4).</summary>
    public int TokenEstimate { get; set; }

    /// <summary>Se foi gravado já compactado (por tool ou pós-compactação).</summary>
    public bool Compacted { get; set; }

    /// <summary>Estratégia aplicada: <c>none</c>, <c>elision</c> ou <c>elision+summary</c>.</summary>
    public string? Strategy { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Usuário dono da run que gravou.</summary>
    public string? CreatedByUserId { get; set; }
}

/// <summary>
/// Registro de auditoria de bloqueio por policy — cada deny efetivo
/// gera uma linha (quem, ação, recurso, statement que casou).
/// </summary>
public class PolicyDenial
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Usuário afetado (null quando a negação não tem usuário).</summary>
    public string? UserId { get; set; }

    /// <summary>Ação negada (mesma do statement).</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Recurso concreto que casou com a regra.</summary>
    public string Resource { get; set; } = string.Empty;

    /// <summary>Id do <see cref="AdminPolicyStatement"/> que negou.</summary>
    public string StatementId { get; set; } = string.Empty;

    /// <summary>Quando (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Auditoria durável de acesso/injeção do vault de secrets. Registra só
/// metadados operacionais — nunca nomes nem valores de secrets.
/// </summary>
public class SecretAccessAudit
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Usuário dono do vault resolvido ou admin que executou manutenção.</summary>
    public string? UserId { get; set; }

    /// <summary>Nível resolvido: <c>merged</c>, <c>global</c>, <c>user</c> ou <c>all</c>.</summary>
    public string Level { get; set; } = string.Empty;

    /// <summary>Ação auditada: <c>inject</c>, <c>resolve</c>, <c>reencrypt</c>, <c>server-resolve</c>, <c>server-backfill</c> ou <c>server-only-omitted</c>.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Superfície de processo (<c>shell</c>, <c>terminal</c>, <c>eval</c>, <c>scm</c>) ou manutenção.</summary>
    public string? Surface { get; set; }

    /// <summary>Contagem de variáveis injetadas ou entradas processadas.</summary>
    public int Count { get; set; }

    /// <summary>Consumer servidor autorizado em resoluções server-only; null nas demais auditorias.</summary>
    public string? Consumer { get; set; }

    /// <summary>Referência/chave resolvida em auditoria server-only — metadata, nunca valor.</summary>
    public string? SecretRef { get; set; }

    /// <summary>Resultado da resolução server-only (<c>resolved</c>, <c>denied</c>, <c>wrong-scope</c>, <c>not-found</c>, <c>error</c>).</summary>
    public string? Result { get; set; }

    /// <summary>Quando (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Item persistido do inbox de atenção do usuário (SPEC-20261022-ade-surfaces
/// RF-C1): algo que pede olhar — run concluída/falha, saída de terminal não
/// lida. Complementa as aprovações em memória (chat esperando decisão) que
/// já alimentam <c>/chats/attention/count</c>; estes sobrevivem a restart e
/// desaparecem ao serem vistos (<c>POST /attention/{key}/seen</c>) ou ao
/// deletar o chat de origem. A chave é estável por origem
/// (<c>run:{id}</c>, <c>term:{id}</c>) — rearmar a mesma origem atualiza o
/// item em vez de duplicar (upsert por <c>UserId+Key</c>).
/// </summary>
public class UserAttention
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do item.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Chave estável da origem (<c>run:{id}</c>, <c>term:{id}</c>).</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Tipo do item: <c>run_completed</c>, <c>run_failed</c>,
    /// <c>terminal</c>.</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Título curto exibido no inbox (nome da run/chat/sessão).</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Chat relacionado, quando houver (permite deep-link e limpeza
    /// junto do chat).</summary>
    public string? ChatId { get; set; }

    /// <summary>Quando o item foi (re)armado (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Registro de ciclo de vida do chat (SPEC-20261115-chat-lifecycle-meta):
/// sobrevive à exclusão da entidade <see cref="Chat"/> para o analytics
/// exibir título/status/resumo e alimentar o popup de chats deletados.
/// No archive, guarda o resumo que o unarchive injeta de volta como
/// contexto; <see cref="RunUsageRecord"/>s do chat seguem intocados
/// (métricas de relatório).
/// </summary>
public class ChatArchiveMeta
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Chat dono do registro (único — upsert por chat).</summary>
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Dono do chat (mesmo da entidade — isolamento/consulta).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Título do chat no momento do archive/delete.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>
    /// Resumo do histórico (LLM com fallback determinístico): exibido no
    /// popup do analytics e re-injetado como marcador
    /// <c>Role="compaction"</c> no unarchive.
    /// </summary>
    public string? Summary { get; set; }

    /// <summary>Estado do ciclo de vida: <c>archived</c> ou <c>deleted</c>.</summary>
    public string Status { get; set; } = "archived";

    /// <summary>Quando o chat foi arquivado (epoch seconds).</summary>
    public long ArchivedAt { get; set; }

    /// <summary>Quando o chat foi deletado (epoch seconds); null enquanto arquivado.</summary>
    public long? DeletedAt { get; set; }

    /// <summary>Criação do registro (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Linha do ledger de uso por run finalizada
/// (SPEC-20261023-run-cost-budgets RF-001): uma por <see cref="RunId"/>,
/// com os tokens reportados pelo provider e o custo calculado pela tabela
/// de preços do modelo — <see cref="CostUsd"/> fica nulo quando o
/// provider não reporta usage ou o modelo não tem preço (nunca estimado).
/// </summary>
public class RunUsageRecord
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Run que gerou o uso (única — escrita idempotente).</summary>
    public string RunId { get; set; } = string.Empty;

    /// <summary>Chat da run.</summary>
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Dono da run (mesmo da raiz — filhos de delegate_task herdam).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Run pai quando spawnada por <c>delegate_task</c>; null = raiz.</summary>
    public string? ParentRunId { get; set; }

    /// <summary>Modelo efetivo da run.</summary>
    public string? ModelId { get; set; }

    /// <summary>Steps executados no tool loop.</summary>
    public int Steps { get; set; }

    /// <summary>Prompt tokens reportados pelo provider.</summary>
    public long PromptTokens { get; set; }

    /// <summary>Completion tokens reportados pelo provider.</summary>
    public long CompletionTokens { get; set; }

    /// <summary>Reasoning tokens reportados pelo provider.</summary>
    public long ReasoningTokens { get; set; }

    /// <summary>Custo em USD (preços do <c>ModelEntry.MetaJson.cost</c>); null = desconhecido.</summary>
    public double? CostUsd { get; set; }

    /// <summary>Gravação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Política de budget por sujeito (SPEC-20261023-run-cost-budgets
/// RF-002/003/004): <see cref="Subject"/> é <c>user:{id}</c>,
/// <c>group:{id}</c> ou <c>global</c>. Precedência por campo: usuário →
/// menor valor entre os grupos do usuário → global. Campos nulos = sem
/// teto naquela dimensão; sem nenhuma policy = comportamento atual
/// (ilimitado).
/// </summary>
public class BudgetPolicy
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Sujeito da política: <c>user:{id}</c>, <c>group:{id}</c> ou <c>global</c>.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>Teto de custo USD por run (inclui custo dos filhos na cadeia).</summary>
    public double? UsdPerRun { get; set; }

    /// <summary>Teto de custo USD por mês UTC por usuário.</summary>
    public double? UsdPerMonth { get; set; }

    /// <summary>Teto de tokens (prompt+completion) por mês UTC por usuário.</summary>
    public long? TokensPerMonth { get; set; }

    /// <summary>Tier máximo de preço de modelo elegível (0-3); null = qualquer.</summary>
    public int? MaxModelTier { get; set; }

    /// <summary>Nota administrativa.</summary>
    public string? Note { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>
/// Dataset de avaliação de agente (SPEC-20261023-agent-evals RF-001):
/// conjunto nomeado de casos de teste do dono.
/// </summary>
public class EvalDataset
{
    /// <summary>Identificador único (Guid).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do dataset — evals consomem provider do dono.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Nome do dataset.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Descrição opcional.</summary>
    public string? Description { get; set; }

    /// <summary>Tags, serializadas como JSON array.</summary>
    public string TagsJson { get; set; } = "[]";

    /// <summary>Casos do dataset.</summary>
    public List<EvalCase> Cases { get; set; } = [];

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>Caso de avaliação: prompt + expectativa + grader.</summary>
public class EvalCase
{
    /// <summary>Identificador único (Guid).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dataset ao qual o caso pertence.</summary>
    public string DatasetId { get; set; } = string.Empty;

    /// <summary>Prompt enviado ao agente.</summary>
    public string Prompt { get; set; } = string.Empty;

    /// <summary>Valor esperado (exact/contains/regex).</summary>
    public string? Expected { get; set; }

    /// <summary>
    /// Grader: <c>exact|contains|regex|rubric|trajectory</c>.
    /// </summary>
    public string Grader { get; set; } = "exact";

    /// <summary>Rubrica (texto) para o grader <c>rubric</c> (LLM-as-judge).</summary>
    public string? Rubric { get; set; }

    /// <summary>Tools esperadas na trajetória (JSON array), grader <c>trajectory</c>.</summary>
    public string? ExpectToolsJson { get; set; }

    /// <summary>Tools proibidas na trajetória (JSON array), grader <c>trajectory</c>.</summary>
    public string? ForbidToolsJson { get; set; }

    /// <summary>Máximo de steps permitido, grader <c>trajectory</c>.</summary>
    public int? MaxSteps { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Execução de um dataset contra um alvo (modelo + opcional agent +
/// toolset), com k repetições por caso (pass@k).
/// </summary>
public class EvalRun
{
    /// <summary>Identificador único (Guid).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dataset executado.</summary>
    public string DatasetId { get; set; } = string.Empty;

    /// <summary>Dono (paga o custo das runs filhas).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Modelo alvo.</summary>
    public string ModelId { get; set; } = string.Empty;

    /// <summary>Agent/persona opcional (Params["agent"] da run).</summary>
    public string? AgentName { get; set; }

    /// <summary>Toolset permitida (JSON array → ToolIds do request).</summary>
    public string? ToolsetJson { get; set; }

    /// <summary>Params restritos repassados às runs filhas (JSON object —
    /// SPEC-20261229 RF: apenas chaves validadas como <c>fusionRouter</c>).</summary>
    public string? ParamsJson { get; set; }

    /// <summary>Repetições por caso (pass@k).</summary>
    public int K { get; set; } = 1;

    /// <summary>Concorrência máxima de runs filhas.</summary>
    public int Concurrency { get; set; } = 2;

    /// <summary>Status: <c>pending|running|done|failed</c>.</summary>
    public string Status { get; set; } = "pending";

    /// <summary>Total de unidades (casos × k).</summary>
    public int TotalJobs { get; set; }

    /// <summary>Unidades concluídas (progresso).</summary>
    public int DoneJobs { get; set; }

    /// <summary>Erro final, quando <c>failed</c>.</summary>
    public string? Error { get; set; }

    /// <summary>Início (epoch seconds).</summary>
    public long? StartedAt { get; set; }

    /// <summary>Fim (epoch seconds).</summary>
    public long? FinishedAt { get; set; }
}

/// <summary>Resultado de um caso×repetição dentro de um EvalRun.</summary>
public class EvalResult
{
    /// <summary>Identificador único (Guid).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>EvalRun pai.</summary>
    public string EvalRunId { get; set; } = string.Empty;

    /// <summary>Caso avaliado.</summary>
    public string CaseId { get; set; } = string.Empty;

    /// <summary>Índice da repetição (0..k-1).</summary>
    public int Rep { get; set; }

    /// <summary>ChatRun filha (transcript).</summary>
    public string? ChatRunId { get; set; }

    /// <summary>Chat efêmero da execução (link do transcript).</summary>
    public string? ChatId { get; set; }

    /// <summary>Passou no grader.</summary>
    public bool Pass { get; set; }

    /// <summary>Score 0-1 (rubric); null para graders binários.</summary>
    public double? Score { get; set; }

    /// <summary>Detalhe do grader (JSON — asserts, rationale, erros).</summary>
    public string? GraderDetailJson { get; set; }

    /// <summary>Resposta final do assistente avaliada.</summary>
    public string? FinalAnswer { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>Ponteiro nomeado para um EvalRun usado como baseline.</summary>
public class EvalBaseline
{
    /// <summary>Identificador único (Guid).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Nome da baseline (único por usuário).</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>EvalRun apontado.</summary>
    public string EvalRunId { get; set; } = string.Empty;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>Plataformas de mensageria suportadas pelo gateway.</summary>
public static class GatewayPlatforms
{
    /// <summary>Telegram Bot API.</summary>
    public const string Telegram = "telegram";

    /// <summary>Slack Events/Web API.</summary>
    public const string Slack = "slack";

    /// <summary>Microsoft Teams/Bot Framework Connector.</summary>
    public const string Teams = "teams";

    /// <summary>True quando a plataforma é suportada.</summary>
    public static bool IsSupported(string? platform) =>
        string.Equals(platform, Telegram, StringComparison.OrdinalIgnoreCase)
        || string.Equals(platform, Slack, StringComparison.OrdinalIgnoreCase)
        || string.Equals(platform, Teams, StringComparison.OrdinalIgnoreCase);
}

/// <summary>Políticas de tools para runs originadas no gateway.</summary>
public static class GatewayToolsPolicies
{
    /// <summary>Somente leitura + memória + web (default) — allowlist fixa.</summary>
    public const string Restricted = "restricted";

    /// <summary>Toolset normal do chat com os approval tiers existentes.</summary>
    public const string Standard = "standard";

    /// <summary>ToolIds da política <see cref="Restricted"/> (SPEC-20261023-messaging-gateway RF-005).</summary>
    /// <remarks>
    /// Somente leitura: sem escrita na memória do dono
    /// (<c>memory_save</c>/<c>memory_learn</c>) nem <c>ask_user</c> —
    /// input de terceiros não entra na memória sem opt-in e o peer
    /// externo não consegue responder approvals (web-only).
    /// </remarks>
    public static readonly IReadOnlyList<string> RestrictedToolIds =
    [
        "builtin:web_search", "builtin:fetch_url",
        "builtin:memory_search",
        "builtin:context_compact", "builtin:context_notes",
        "builtin:context_recovery", "builtin:context_save",
        "builtin:todo_write", "builtin:skill", "builtin:specs",
    ];
}

/// <summary>
/// Canal de gateway de mensageria do usuário-dono
/// (SPEC-20261023-messaging-gateway): cada usuário pluga seu próprio bot.
/// O <see cref="Id"/> é o token público do endpoint de webhook;
/// <see cref="SecretRef"/> aponta para o segredo real no
/// <c>UserSecretsService</c> (nunca em texto plano aqui).
/// </summary>
public class GatewayChannel
{
    /// <summary>Identificador único (Guid) — também token do webhook.</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Usuário dono do canal.</summary>
    public string OwnerUserId { get; set; } = string.Empty;

    /// <summary>Plataforma (<see cref="GatewayPlatforms"/>).</summary>
    public string Platform { get; set; } = GatewayPlatforms.Telegram;

    /// <summary>
    /// Nome do segredo no <c>UserSecretsService</c> do dono que guarda o
    /// token do bot (ex.: <c>GATEWAY_BOT_ABC123</c>).
    /// </summary>
    public string SecretRef { get; set; } = string.Empty;

    /// <summary>
    /// Nome do segredo no <c>UserSecretsService</c> do dono que guarda o
    /// segredo de verificação da plataforma (ex.: Slack signing secret);
    /// null para plataformas que usam <see cref="WebhookSecret"/> local.
    /// </summary>
    public string? VerificationSecretRef { get; set; }

    /// <summary>
    /// Segredo de verificação inbound exigido no header da plataforma
    /// (Telegram <c>X-Telegram-Bot-Api-Secret-Token</c>) — gerado na
    /// criação; não é segredo de terceiros, é o nosso verificador.
    /// </summary>
    public string WebhookSecret { get; set; } = string.Empty;

    /// <summary>Política de tools (<see cref="GatewayToolsPolicies"/>).</summary>
    public string ToolsPolicy { get; set; } = GatewayToolsPolicies.Restricted;

    /// <summary>Modelo default das runs do canal; null = modelo default do dono.</summary>
    public string? DefaultModelId { get; set; }

    /// <summary>Persona (Skill ativa) aplicada como system das runs.</summary>
    public string? PersonaId { get; set; }

    /// <summary>Canal habilitado para receber updates.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Identidade externa vista num canal (par chat+usuário da plataforma):
/// começa despareada (recebe <see cref="PairingCode"/>) e passa a
/// <see cref="PairedUserId"/> quando o dono vincula na UI.
/// </summary>
public class GatewayPeer
{
    /// <summary>Identificador único (Guid).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Canal onde o peer apareceu.</summary>
    public string ChannelId { get; set; } = string.Empty;

    /// <summary>Id do chat/conversa na plataforma (ex.: chat.id Telegram).</summary>
    public string ExternalChatId { get; set; } = string.Empty;

    /// <summary>Id do usuário na plataforma (ex.: from.id Telegram).</summary>
    public string ExternalUserId { get; set; } = string.Empty;

    /// <summary>Username/nome de exibição na plataforma, quando presente.</summary>
    public string? ExternalName { get; set; }

    /// <summary>Código de pareamento ativo (6 dígitos, TTL, one-shot).</summary>
    public string? PairingCode { get; set; }

    /// <summary>Expiração do código (epoch seconds).</summary>
    public long? PairingExpiresAt { get; set; }

    /// <summary>Tentativas falhas de pair com o código atual (cap 5).</summary>
    public int PairingAttempts { get; set; }

    /// <summary>Usuário interno vinculado; null = aguardando pareamento.</summary>
    public string? PairedUserId { get; set; }

    /// <summary>Momento do pareamento (epoch seconds).</summary>
    public long? PairedAt { get; set; }

    /// <summary>Pareamento revogado manualmente; exige novo código antes de autorizar.</summary>
    public bool PairingRevoked { get; set; }

    /// <summary>Peer bloqueado: nunca executa run nem recebe novo código.</summary>
    public bool Blocked { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Sessão persistente de um peer pareado: um <see cref="Chat"/> por
/// (channel, peer) — a conversa do Telegram aparece na sidebar do dono.
/// </summary>
public class GatewaySession
{
    /// <summary>Identificador único (Guid).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Peer pareado dono da sessão (único).</summary>
    public string PeerId { get; set; } = string.Empty;

    /// <summary>Chat persistente da conversa.</summary>
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última mensagem inbound processada (epoch seconds).</summary>
    public long LastInboundAt { get; set; }
}

/// <summary>
/// Evento inbound já aceito pelo gateway, usado para idempotência de retries
/// da plataforma (ex.: Slack <c>event_id</c>). A unicidade por
/// (canal,evento) é enforce no banco e o processamento acontece só após a
/// reserva.
/// </summary>
public class GatewayInboundEvent
{
    /// <summary>Identificador único (Guid).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Canal que recebeu o evento.</summary>
    public string ChannelId { get; set; } = string.Empty;

    /// <summary>Id único do evento na plataforma.</summary>
    public string EventId { get; set; } = string.Empty;

    /// <summary>Id da mensagem na plataforma, quando presente.</summary>
    public string? MessageId { get; set; }

    /// <summary>Reserva/processamento (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Auditoria de entregas do gateway (mesmo espírito de
/// <c>AutomationHookDelivery</c>): direção in/out, status e trecho.
/// </summary>
public class GatewayDelivery
{
    /// <summary>Identificador único (Guid).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Canal envolvido.</summary>
    public string ChannelId { get; set; } = string.Empty;

    /// <summary>Peer envolvido, quando resolvido.</summary>
    public string? PeerId { get; set; }

    /// <summary>Direção: <c>in</c> (mensagem recebida) ou <c>out</c> (resposta enviada).</summary>
    public string Direction { get; set; } = "in";

    /// <summary>
    /// Status: <c>accepted</c>/<c>pairing</c>/<c>blocked</c>/<c>filtered</c>/
    /// <c>rejected</c> (in) ou <c>ok</c>/<c>failed</c> (out).
    /// </summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Id da mensagem/update na plataforma, quando presente.</summary>
    public string? MessageId { get; set; }

    /// <summary>Run criada pela mensagem inbound, quando aplicável.</summary>
    public string? RunId { get; set; }

    /// <summary>Trecho do conteúdo (≤200 chars, sanitizado de segredos).</summary>
    public string? Excerpt { get; set; }

    /// <summary>Erro registrado, quando falho.</summary>
    public string? Error { get; set; }

    /// <summary>Recebimento/envio (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Tema customizado do usuário (SPEC-20261018-themes-custom): JSON de tokens
/// validado que vira variáveis CSS na UI. O tema ativo é marcado por
/// <see cref="Active"/> e a seleção (builtin/instância/custom) vive em
/// <c>User.SettingsJson["theme"]</c>.
/// </summary>
public class UserTheme
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do tema.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Slug do tema (kebab-case) — único por usuário; vira classe <c>theme-{id}</c>.</summary>
    public string ThemeId { get; set; } = string.Empty;

    /// <summary>Nome de exibição.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Payload JSON do tema validado (dark/light/vars).</summary>
    public string Json { get; set; } = "{}";

    /// <summary>Verdadeiro quando este tema custom é a seleção ativa do usuário.</summary>
    public bool Active { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>
/// Regra de permissão ordenada do usuário
/// (SPEC-20261018-permissions-v2 RF-001): par
/// <see cref="Action"/>/<see cref="Resource"/> (glob) com efeito
/// <c>allow|ask|deny</c>, avaliada em ordem — last-match-wins — depois
/// das admin policies e antes das aprovações salvas/preset.
/// </summary>
public class UserPermissionRule
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da regra.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Ação alvo: <c>read|edit|glob|grep|shell|subagent|skill|
    /// question|webfetch|websearch|external_directory|mcp[:server]</c>.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>Recurso em glob: <c>tool</c>, <c>tool:argprefix*</c> ou
    /// <c>*</c> (global); para <c>external_directory</c>, glob de path.</summary>
    public string Resource { get; set; } = "*";

    /// <summary>Efeito: <c>allow</c>, <c>ask</c> ou <c>deny</c>.</summary>
    public string Effect { get; set; } = "ask";

    /// <summary>Posição na ordenação — a última regra que casa decide.</summary>
    public int Position { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Aprovação durável ("sempre") de uma call de tool
/// (SPEC-20261018-permissions-v2 RF-002): sobrevive a restart e vale em
/// todos os chats do mesmo <see cref="Workdir"/>. <see cref="Decision"/>
/// <c>allow</c> auto-aprova; <c>deny</c> bloqueia (rejeição durável,
/// revogável via Settings).
/// </summary>
public class SavedApproval
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono da aprovação.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Diretório de trabalho normalizado da run (base, não o
    /// worktree isolado) — a aprovação vale para qualquer chat nele.</summary>
    public string Workdir { get; set; } = string.Empty;

    /// <summary>Nome da tool da call (como anunciada ao provider).</summary>
    public string Tool { get; set; } = string.Empty;

    /// <summary>Padrão de argumentos salvo — glob no mesmo formato de
    /// <c>PermissionRuleset.ArgPattern</c> (<c>exec:git</c>,
    /// <c>write:src/**</c>, <c>*</c>).</summary>
    public string ArgPattern { get; set; } = "*";

    /// <summary>Decisão gravada: <c>allow</c> ou <c>deny</c>.</summary>
    public string Decision { get; set; } = "allow";

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

/// <summary>
/// Contexto estruturado do wizard de geração
/// (SPEC-20261027-context-gen-wizard RF-001): persona, estilo, projetos e
/// integrações capturados antes do primeiro prompt — um registro ativo
/// por usuário (upsert no POST).
/// </summary>
public class GenerationContextEntry
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do contexto — único (1 contexto ativo por usuário).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Payload JSON validado (GenerationContext, schema version="1").</summary>
    public string Json { get; set; } = "{}";

    /// <summary>Último chat criado via <c>POST /gen-context/generate</c>.</summary>
    public string? LastChatId { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>
/// Insight materializado de um chat (SPEC-20261104-session-insights-v2):
/// classificação heurística (tamanho/categoria/issues) computada de forma
/// incremental e última análise LLM gerada sob demanda — um registro por chat.
/// </summary>
public class ChatInsight
{
    /// <summary>Chat dono do insight — PK (1 insight por chat).</summary>
    [System.ComponentModel.DataAnnotations.Key]
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Dono do chat (consultas admin agregadas por período).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Classe de tamanho: XS | S | M | L | XL.</summary>
    public string SizeClass { get; set; } = "XS";

    /// <summary>Categoria determinística (feature, bugfix, research…) ou
    /// <c>uncategorized</c>.</summary>
    public string Category { get; set; } = "uncategorized";

    /// <summary>Issues agregadas das runs, JSON
    /// <c>[{label, impact, description, count}]</c>.</summary>
    public string IssuesJson { get; set; } = "[]";

    /// <summary>Timeline de eventos relevantes, JSON
    /// <c>[{at, kind, title, ref}]</c> (cap 100).</summary>
    public string TimelineJson { get; set; } = "[]";

    /// <summary>Métricas agregadas snapshot, JSON
    /// <c>{tokensIn, tokensOut, costUsd, runs, userMessages}</c>.</summary>
    public string MetricsJson { get; set; } = "{}";

    /// <summary>Última análise LLM persistida, JSON
    /// <c>{summary, issues[], improvedPrompt, changes[], actionItems[],
    /// knowledgeUsed[]}</c>; null até o primeiro generate.</summary>
    public string? AnalysisJson { get; set; }

    /// <summary>Modelo que gerou a análise atual.</summary>
    public string? ModelId { get; set; }

    /// <summary>Último run incluído na heurística (recálculo incremental).</summary>
    public string? LastRunId { get; set; }

    /// <summary>Geração da análise atual (epoch seconds; null = nunca).</summary>
    public long? GeneratedAt { get; set; }

    /// <summary>Última atualização da heurística (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>
/// Página publicada da wiki organizacional de um repositório
/// (SPEC-20261212-repo-wiki). Não há isolamento por usuário: depois de
/// aprovada, a página é conhecimento operacional compartilhado da organização
/// para aquele <see cref="RepoSlug"/>.
/// </summary>
public class RepoWikiPage
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Repo normalizado (<c>owner/repo</c> lowercase).</summary>
    public string RepoSlug { get; set; } = string.Empty;

    /// <summary>Slug kebab-case da página, único dentro do repo.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>Título curto da página.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Kind fechado: overview, architecture, operations, conventions,
    /// decisions, pitfalls, runbook ou reference.</summary>
    public string Kind { get; set; } = "reference";

    /// <summary>Resumo curto usado em listagem/retrieval.</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>Conteúdo markdown publicado.</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>Fonte fechada: manual, agent, bootstrap, repo-file ou deepwiki.</summary>
    public string Source { get; set; } = "manual";

    /// <summary>Usuário que criou a versão inicial, quando conhecido.</summary>
    public string? CreatedByUserId { get; set; }

    /// <summary>Admin que aprovou a versão publicada.</summary>
    public string? ApprovedByUserId { get; set; }

    /// <summary>Hash SHA-256 do conteúdo publicado.</summary>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Primeira publicação aprovada (epoch seconds).</summary>
    public long PublishedAt { get; set; }

    /// <summary>Última atualização/publicação (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

/// <summary>
/// Sugestão de criação/atualização da wiki organizacional. Só vira página
/// depois de aprovação administrativa; rejeições preservam auditoria.
/// </summary>
public class RepoWikiSuggestion
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Repo normalizado (<c>owner/repo</c> lowercase).</summary>
    public string RepoSlug { get; set; } = string.Empty;

    /// <summary>Página existente que a sugestão atualiza; null = nova página.</summary>
    public string? PageId { get; set; }

    /// <summary>Slug kebab-case proposto.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>Título proposto.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Kind proposto.</summary>
    public string Kind { get; set; } = "reference";

    /// <summary>Resumo proposto.</summary>
    public string ProposedSummary { get; set; } = string.Empty;

    /// <summary>Conteúdo markdown proposto.</summary>
    public string ProposedContent { get; set; } = string.Empty;

    /// <summary>Por que a sugestão é útil/confiável.</summary>
    public string Rationale { get; set; } = string.Empty;

    /// <summary>Fontes rastreáveis em JSON array.</summary>
    public string SourcesJson { get; set; } = "[]";

    /// <summary>Status: pending, approved ou rejected.</summary>
    public string Status { get; set; } = "pending";

    /// <summary>Origem da proposta: manual, agent, bootstrap, repo-file ou deepwiki.</summary>
    public string Source { get; set; } = "manual";

    /// <summary>Usuário/serviço que propôs.</summary>
    public string? ProposedByUserId { get; set; }

    /// <summary>Admin revisor.</summary>
    public string? ReviewedByUserId { get; set; }

    /// <summary>Nota opcional da revisão/rejeição.</summary>
    public string? ReviewNote { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Revisão (epoch seconds; null enquanto pendente).</summary>
    public long? ReviewedAt { get; set; }
}

/// <summary>Marker persistente de bootstrap/refresh da wiki por repo.</summary>
public class RepoWikiBootstrap
{
    /// <summary>Repo normalizado — chave primária lógica.</summary>
    [System.ComponentModel.DataAnnotations.Key]
    public string RepoSlug { get; set; } = string.Empty;

    /// <summary>Status: queued, running, succeeded ou failed.</summary>
    public string Status { get; set; } = "queued";

    /// <summary>Última razão/erro genérico, sem segredos ou PII.</summary>
    public string? Reason { get; set; }

    /// <summary>Usuário que pediu refresh manual, quando aplicável.</summary>
    public string? RequestedByUserId { get; set; }

    /// <summary>Criação do marker (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última tentativa (epoch seconds; null antes da primeira).</summary>
    public long? LastAttemptAt { get; set; }

    /// <summary>Último sucesso (epoch seconds; null se nunca).</summary>
    public long? LastSuccessAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }
}

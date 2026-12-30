// Constantes de colunas compartilhadas pelas migrations.
namespace OpenWebUI.Infrastructure.Data;

/// <summary>Column name constants shared by migrations (kept outside the Migrations namespace so coverage instrumentation applies).</summary>
internal static class MigrationIndexColumns
{
    /// <summary>Index columns for the AddChatJobs migration.</summary>
    internal static class AddChatJobs
    {
        internal static readonly string[] UserIdStartedAtColumns = ["UserId", "StartedAt"];
    }

    /// <summary>Index columns for the AddChatRuns migration.</summary>
    internal static class AddChatRuns
    {
        internal static readonly string[] UserIdCreatedAtColumns = ["UserId", "CreatedAt"];
    }

    /// <summary>Index columns for the AddChatTaskLists migration.</summary>
    internal static class AddChatTaskLists
    {
        internal static readonly string[] WorkdirCreatedAtColumns = ["Workdir", "CreatedAt"];
    }

    /// <summary>Index columns for the AddContextSnapshots migration.</summary>
    internal static class AddContextSnapshots
    {
        internal static readonly string[] ChatIdVersionColumns = ["ChatId", "Version"];
    }

    /// <summary>Index columns for the AgentEvals migration.</summary>
    internal static class AgentEvals
    {
        internal static readonly string[] EvalRunIdCaseIdColumns = ["EvalRunId", "CaseId"];
        internal static readonly string[] UserIdCreatedAtColumns = ["UserId", "CreatedAt"];
        internal static readonly string[] UserIdStartedAtColumns = ["UserId", "StartedAt"];
    }

    /// <summary>Index columns for the AgentMemory migration.</summary>
    internal static class AgentMemory
    {
        internal static readonly string[] UserIdScopeColumns = ["UserId", "Scope"];
    }

    /// <summary>Index columns for the AgentPersonas migration.</summary>
    internal static class AgentPersonas
    {
        internal static readonly string[] PersonaIdChatKeyColumns = ["PersonaId", "ChatKey"];
        internal static readonly string[] PersonaIdTimestampColumns = ["PersonaId", "Timestamp"];
    }

    /// <summary>Index columns for the Automations migration.</summary>
    internal static class Automations
    {
        internal static readonly string[] EnabledNextRunAtColumns = ["Enabled", "NextRunAt"];
        internal static readonly string[] UserIdUpdatedAtColumns = ["UserId", "UpdatedAt"];
    }

    /// <summary>Index columns for the HarnessSeams migration.</summary>
    internal static class HarnessSeams
    {
        internal static readonly string[] HookIdReceivedAtColumns = ["HookId", "ReceivedAt"];
        internal static readonly string[] TeamIdStatusColumns = ["TeamId", "Status"];
    }

    /// <summary>Index columns for the InitialSchema migration.</summary>
    internal static class InitialSchema
    {
        internal static readonly string[] UserIdCommandColumns = ["UserId", "Command"];
        internal static readonly string[] UserIdFolderIdColumns = ["UserId", "FolderId"];
        internal static readonly string[] UserIdMessageIdColumns = ["UserId", "MessageId"];
        internal static readonly string[] UserIdUpdatedAtColumns = ["UserId", "UpdatedAt"];
    }

    /// <summary>Index columns for the Instincts migration.</summary>
    internal static class Instincts
    {
        internal static readonly string[] UserIdStatusColumns = ["UserId", "Status"];
    }

    /// <summary>Index columns for the Knowledge migration.</summary>
    internal static class Knowledge
    {
        internal static readonly string[] CollectionIdFileIdColumns = ["CollectionId", "FileId"];
        internal static readonly string[] UserIdNameColumns = ["UserId", "Name"];
    }

    /// <summary>Index columns for the MessagingGateway migration.</summary>
    internal static class MessagingGateway
    {
        internal static readonly string[] ChannelIdCreatedAtColumns = ["ChannelId", "CreatedAt"];
        internal static readonly string[] ChannelIdExternalChatIdExternalUserIdColumns = ["ChannelId", "ExternalChatId", "ExternalUserId"];
    }

    /// <summary>Index columns for the ModelCombos migration.</summary>
    internal static class ModelCombos
    {
        internal static readonly string[] UserIdNameColumns = ["UserId", "Name"];
    }

    /// <summary>Index columns for the RepoWiki migration.</summary>
    internal static class RepoWiki
    {
        internal static readonly string[] RepoSlugSlugColumns = ["RepoSlug", "Slug"];
        internal static readonly string[] RepoSlugSlugStatusColumns = ["RepoSlug", "Slug", "Status"];
        internal static readonly string[] RepoSlugUpdatedAtColumns = ["RepoSlug", "UpdatedAt"];
        internal static readonly string[] StatusCreatedAtColumns = ["Status", "CreatedAt"];
    }

    /// <summary>Index columns for the RunArtifacts migration.</summary>
    internal static class RunArtifacts
    {
        internal static readonly string[] ChatIdArtifactKeyVersionColumns = ["ChatId", "ArtifactKey", "Version"];
        internal static readonly string[] UserIdChatIdRunIdUpdatedAtColumns = ["UserId", "ChatId", "RunId", "UpdatedAt"];
    }

}

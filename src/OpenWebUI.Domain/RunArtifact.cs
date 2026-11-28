namespace OpenWebUI.Domain;

/// <summary>Lifecycle de revisão de um artifact de run.</summary>
public static class RunArtifactStatus
{
    /// <summary>Rascunho gerado pelo agente.</summary>
    public const string Draft = "draft";
    /// <summary>Aguardando revisão humana.</summary>
    public const string InReview = "in_review";
    /// <summary>Aprovado pelo dono do chat.</summary>
    public const string Approved = "approved";
    /// <summary>Rejeitado pelo dono do chat.</summary>
    public const string Rejected = "rejected";
    /// <summary>Substituído por versão mais nova.</summary>
    public const string Superseded = "superseded";
}

/// <summary>
/// Artifact first-class produzido por uma run
/// (SPEC-20261128-artifact-review-loop): plano, diff, evidência browser,
/// documento ou imagem com lifecycle, versionamento e feedback humano.
/// </summary>
public class RunArtifact
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Dono do chat/run (isolamento multiusuário).</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Chat dono do artifact.</summary>
    public string ChatId { get; set; } = string.Empty;

    /// <summary>Run que produziu o artifact.</summary>
    public string RunId { get; set; } = string.Empty;

    /// <summary>Chave lógica estável usada para versionamento (ex.: plan:{chatId}).</summary>
    public string ArtifactKey { get; set; } = string.Empty;

    /// <summary>Tipo: plan, diff, verification, walkthrough, image, browser_evidence ou document.</summary>
    public string Type { get; set; } = "document";

    /// <summary>Título curto exibido no painel.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Status de revisão (ver <see cref="RunArtifactStatus"/>).</summary>
    public string Status { get; set; } = RunArtifactStatus.Draft;

    /// <summary>Versão monotônica dentro da chave lógica.</summary>
    public int Version { get; set; } = 1;

    /// <summary>Referência externa/relativa do conteúdo (path, URL interna ou checkpoint hash).</summary>
    public string? ContentRef { get; set; }

    /// <summary>Conteúdo textual sanitizado (markdown/diff/json), truncado no limite do serviço.</summary>
    public string? Content { get; set; }

    /// <summary>Resumo curto para listagens/preview.</summary>
    public string? Summary { get; set; }

    /// <summary>Metadata JSON específica do tipo.</summary>
    public string MetadataJson { get; set; } = "{}";

    /// <summary>Usuário que tomou a última decisão de review, quando houve.</summary>
    public string? ReviewedByUserId { get; set; }

    /// <summary>Timestamp da última decisão de review (epoch seconds).</summary>
    public long? ReviewedAt { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }

    /// <summary>Última atualização (epoch seconds).</summary>
    public long UpdatedAt { get; set; }

    /// <summary>Comentários de revisão.</summary>
    public List<RunArtifactComment> Comments { get; set; } = [];
}

/// <summary>Comentário humano em um artifact de run.</summary>
public class RunArtifactComment
{
    /// <summary>Identificador único (GUID).</summary>
    public string Id { get; set; } = Guid.NewGuid().ToString();

    /// <summary>Artifact comentado.</summary>
    public string ArtifactId { get; set; } = string.Empty;

    /// <summary>Navegação para o artifact.</summary>
    public RunArtifact? Artifact { get; set; }

    /// <summary>Autor do comentário.</summary>
    public string UserId { get; set; } = string.Empty;

    /// <summary>Texto do comentário.</summary>
    public string Content { get; set; } = string.Empty;

    /// <summary>Status associado quando o comentário acompanha decisão; null = comentário simples.</summary>
    public string? Status { get; set; }

    /// <summary>Criação (epoch seconds).</summary>
    public long CreatedAt { get; set; }
}

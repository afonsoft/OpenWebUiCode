namespace OpenWebUI.Application.Contracts;

/// <summary>Resumo de artifact para listagens do painel.</summary>
public sealed record RunArtifactListItem(
    string Id, string ChatId, string RunId, string Type, string Title,
    string Status, int Version, string? ContentRef, string? Summary,
    string MetadataJson, long CreatedAt, long UpdatedAt, int CommentCount);

/// <summary>Comentário de revisão de artifact.</summary>
public sealed record RunArtifactCommentItem(
    string Id, string UserId, string Content, string? Status, long CreatedAt);

/// <summary>Detalhe de artifact com conteúdo truncado e comentários.</summary>
public sealed record RunArtifactDetail(
    string Id, string ChatId, string RunId, string Type, string Title,
    string Status, int Version, string? ContentRef, string? Content,
    bool ContentTruncated, string? Summary, string MetadataJson,
    string? ReviewedByUserId, long? ReviewedAt, long CreatedAt, long UpdatedAt,
    IReadOnlyList<RunArtifactCommentItem> Comments);

/// <summary>Payload de comentário simples.</summary>
public sealed record RunArtifactCommentRequest(string? Content);

/// <summary>Payload de decisão de revisão.</summary>
public sealed record RunArtifactStatusRequest(string? Status, string? Comment);

/// <summary>Resultado de decisão de revisão.</summary>
public sealed record RunArtifactStatusResponse(string Id, string Status, long? ReviewedAt);

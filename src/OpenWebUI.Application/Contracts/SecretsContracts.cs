namespace OpenWebUI.Application.Contracts;

/// <summary>Secret resolvido para listagem (SPEC-20261017-agent-secrets-env) — sem valor.</summary>
/// <param name="Name">Nome da variável de ambiente.</param>
/// <param name="Source"><c>user</c> (override do usuário) ou <c>global</c> (default do admin).</param>
/// <param name="CreatedAt">Epoch seconds da criação.</param>
/// <param name="UpdatedAt">Epoch seconds da última edição.</param>
/// <param name="Scopes">Superfícies efetivas: shell, terminal, eval e/ou scm.</param>
public sealed record SecretEntryResponse(
    string Name, string Source, long CreatedAt, long UpdatedAt,
    IReadOnlyList<string>? Scopes = null);

/// <summary>Body do PUT de secret — write-only (o valor nunca volta).</summary>
/// <param name="Value">Valor do secret (até 8KB).</param>
/// <param name="Scopes">Superfícies opcionais; omitir preserva o valor existente.</param>
public sealed record SecretUpsertRequest(
    string? Value, IReadOnlyList<string>? Scopes = null);

/// <summary>Resposta do upsert — confirma o nome, nunca o valor.</summary>
/// <param name="Name">Nome persistido.</param>
public sealed record SecretUpsertResponse(string Name);

/// <summary>Resultado agregado da re-criptografia/migração explícita do vault.</summary>
/// <param name="Levels">Quantidade de níveis (global + vaults de usuário) processados.</param>
/// <param name="Migrated">Entradas v1 plaintext convertidas para o formato atual.</param>
/// <param name="Reencrypted">Entradas já criptografadas regravadas com o provider atual.</param>
/// <param name="Failed">Entradas preservadas porque não puderam ser descriptografadas.</param>
public sealed record SecretReencryptResult(
    int Levels, int Migrated, int Reencrypted, int Failed);

/// <summary>Evento de auditoria do vault — nunca contém valores; eventos server-only podem conter metadata da referência.</summary>
/// <param name="Id">Identificador do evento.</param>
/// <param name="UserId">Usuário afetado; null para processo global/manutenção sem usuário.</param>
/// <param name="Level">Nível resolvido: merged, global, user, all ou server.</param>
/// <param name="Action">Ação auditada: inject, resolve, reencrypt, server-resolve ou server-backfill.</param>
/// <param name="Surface">Superfície de processo ou maintenance.</param>
/// <param name="Count">Contagem de variáveis injetadas/processadas.</param>
/// <param name="CreatedAt">Epoch seconds do evento.</param>
/// <param name="Consumer">Consumer servidor autorizado em eventos server-only.</param>
/// <param name="SecretRef">Referência metadata-only do secret server-only; nunca o valor.</param>
/// <param name="Result">Resultado da resolução/backfill server-only.</param>
public sealed record SecretAccessAuditResponse(
    string Id, string? UserId, string Level, string Action,
    string? Surface, int Count, long CreatedAt,
    string? Consumer = null, string? SecretRef = null, string? Result = null);

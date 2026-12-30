using System.Text.Json;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Domain;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// Regra de acesso a modelos custom usada pela listagem/seleção e pela
/// resolução de variants: owner/admin passam; sem grants vale a visibilidade
/// já filtrada pelo chamador; com grants é preciso casar read/write por
/// usuário, grupo ou wildcard. Aceita as grafias persistidas snake_case e
/// camelCase para preservar bases legadas sem regravar dados.
/// </summary>
public static class ModelAccessControl
{
    /// <summary>Verifica se o usuário tem pelo menos leitura na entry.</summary>
    public static bool HasAccess(
        User user, string ownerUserId, string? grantsJson,
        IReadOnlySet<string> groupIds)
    {
        if (ownerUserId == user.Id || user.Role == UserRoles.Admin)
        {
            return true;
        }
        if (string.IsNullOrWhiteSpace(grantsJson))
        {
            return true;
        }
        try
        {
            using var doc = JsonDocument.Parse(grantsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return false;
            }
            var any = false;
            foreach (var grant in doc.RootElement.EnumerateArray())
            {
                any = true;
                if (grant.ValueKind != JsonValueKind.Object)
                {
                    return false;
                }
                if (IsReadGrant(grant, user, groupIds))
                {
                    return true;
                }
            }
            return !any;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsReadGrant(
        JsonElement grant, User user, IReadOnlySet<string> groupIds)
    {
        var permission = GetString(grant, "permission", "Permission");
        if (permission is not ("read" or "write"))
        {
            return false;
        }
        var principalType = GetString(grant,
            "principal_type", "principalType", "PrincipalType");
        var principalId = GetString(grant,
            "principal_id", "principalId", "PrincipalId");
        return principalType == "*" || principalId == "*"
            || (principalType == "user" && principalId == user.Id)
            || (principalType == "group" && principalId is not null
                && groupIds.Contains(principalId));
    }

    private static string? GetString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }
        return null;
    }
}

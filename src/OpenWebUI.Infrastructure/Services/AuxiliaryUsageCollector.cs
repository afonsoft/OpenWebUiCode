using System.Collections.Concurrent;

namespace OpenWebUI.Infrastructure.Services;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-008 (I3): coletor por run das
/// chamadas auxiliares de provider que não são steps do tool loop —
/// compaction, correção de structured output, keepalive de cache. São
/// medidas de verdade e serializadas em metadata aditiva por categoria;
/// quando o provider não reporta usage a entrada registra cobertura
/// desconhecida em vez de custo zero fabricado.
/// </summary>
public sealed class AuxiliaryUsageCollector
{
    private readonly ConcurrentQueue<AuxiliaryUsageEntry> _entries = new();

    /// <summary>Uma chamada auxiliar medida (ou explicitamente não medida).</summary>
    public sealed record AuxiliaryUsageEntry(
        string Category, string? ModelId, ProviderUsage? Usage);

    /// <summary>Registra uma chamada auxiliar — <paramref name="usage"/>
    /// null significa provider sem reporte (cobertura desconhecida).</summary>
    public void Record(string category, string? modelId, ProviderUsage? usage) =>
        _entries.Enqueue(new AuxiliaryUsageEntry(category, modelId, usage));

    /// <summary>Snapshot das entradas coletadas até agora.</summary>
    public IReadOnlyList<AuxiliaryUsageEntry> Snapshot() => [.. _entries];
}

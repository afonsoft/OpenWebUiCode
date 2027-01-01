using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OpenWebUI.Application.Contracts;
using OpenWebUI.Infrastructure.Data;
using OpenWebUI.Infrastructure.Services;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// SPEC-20261229-fusion-dynamic-routing RF-008 (I3): chamadas auxiliares
/// controladas pela run são medidas por categoria — nunca fingidas como
/// steps do tool loop nem tratadas como custo zero quando o provider não
/// reporta usage.
/// </summary>
[TestFixture]
public sealed class FusionAuxiliaryUsageTests
{
    [Test]
    public void Collector_RegistraEntradasPorCategoria()
    {
        var collector = new AuxiliaryUsageCollector();
        var usage = new ProviderUsage(100, 20,
            BillableInputTokens: 100, BillableOutputTokens: 20);
        collector.Record("compaction", "anthropic/claude-sonnet-4", usage);
        collector.Record("cache_keepalive", "ollama/qwen3:8b", null);

        var snapshot = collector.Snapshot();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(snapshot, Has.Count.EqualTo(2));
            Assert.That(snapshot[0].Category, Is.EqualTo("compaction"));
            Assert.That(snapshot[0].Usage, Is.Not.Null);
            Assert.That(snapshot[1].Category, Is.EqualTo("cache_keepalive"));
            Assert.That(snapshot[1].Usage, Is.Null,
                "provider sem reporte = cobertura desconhecida, nunca zero fabricado");
        }
    }

    [Test]
    public void Collector_SnapshotEhThreadSafe()
    {
        var collector = new AuxiliaryUsageCollector();
        Parallel.For(0, 200, i =>
            collector.Record("compaction", "m", new ProviderUsage(i, 0)));
        Assert.That(collector.Snapshot(), Has.Count.EqualTo(200));
    }

    [Test]
    public void ContextSummary_CarregaUsageAditivo()
    {
        var usage = new ProviderUsage(50, 10);
        var summary = new ContextSummary("texto", [], [], [], Usage: usage);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(summary.Usage, Is.SameAs(usage));
            // snapshots antigos sem o campo continuam construindo — default null
            var legacy = new ContextSummary("texto", [], [], []);
            Assert.That(legacy.Usage, Is.Null);
        }
    }

    [Test]
    public async Task CompleteWithUsage_PreservaUsageDoProvider()
    {
        var dbPath = Path.Join(Path.GetTempPath(),
            $"openwebui-auxusage-{Guid.NewGuid():N}.db");
        try
        {
            var handler = new StaticHandler(
                "{\"choices\":[{\"message\":{\"content\":\"resumo\"}}]," +
                "\"usage\":{\"prompt_tokens\":42,\"completion_tokens\":7}}");
            await using var db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseSqlite($"Data Source={dbPath}").Options);
            await DatabaseMigrator.MigrateAsync(db);
            var config = new ConfigService(db, TestCache.Create());
            await config.SetAsync("connections", new ConnectionsConfig(
                [], ["http://provider.invalid"], ["k"]));
            var service = new ProviderService(
                new StaticFactory(handler), config,
                NullLogger<ProviderService>.Instance, TestCache.Create(),
                new ConfigurationBuilder().Build());

            var (text, usage) = await service.CompleteWithUsageAsync(
                new ChatCompletionRequest("gpt-test",
                    [new ChatCompletionMessage("user", "oi")], Stream: false));

            using (Assert.EnterMultipleScope())
            {
                Assert.That(text, Is.EqualTo("resumo"));
                Assert.That(usage, Is.Not.Null);
                Assert.That(usage!.PromptTokens, Is.EqualTo(42));
                Assert.That(usage.CompletionTokens, Is.EqualTo(7));
                // OpenAI-shaped: billable input = prompt reportado (RF-008).
                Assert.That(usage.BillableInputTokens, Is.EqualTo(42));
                Assert.That(usage.BillableOutputTokens, Is.EqualTo(7));
            }
        }
        finally
        {
            if (File.Exists(dbPath))
            {
                TestInfra.DeleteDb(dbPath);
            }
        }
    }

    [Test]
    public async Task CompleteAsync_DelegaNaSeamComUsage()
    {
        var dbPath = Path.Join(Path.GetTempPath(),
            $"openwebui-auxusage-{Guid.NewGuid():N}.db");
        try
        {
            var handler = new StaticHandler(
                "{\"choices\":[{\"message\":{\"content\":\"ok\"}}]," +
                "\"usage\":{\"prompt_tokens\":5,\"completion_tokens\":2}}");
            await using var db = new AppDbContext(
                new DbContextOptionsBuilder<AppDbContext>()
                    .UseSqlite($"Data Source={dbPath}").Options);
            await DatabaseMigrator.MigrateAsync(db);
            var config = new ConfigService(db, TestCache.Create());
            await config.SetAsync("connections", new ConnectionsConfig(
                [], ["http://provider.invalid"], ["k"]));
            var service = new ProviderService(
                new StaticFactory(handler), config,
                NullLogger<ProviderService>.Instance, TestCache.Create(),
                new ConfigurationBuilder().Build());

            // O contrato legado segue devolvendo só texto — a seam nova é
            // aditiva e não quebra consumidores existentes.
            var text = await service.CompleteAsync(
                new ChatCompletionRequest("gpt-test",
                    [new ChatCompletionMessage("user", "oi")], Stream: false));
            Assert.That(text, Is.EqualTo("ok"));
        }
        finally
        {
            if (File.Exists(dbPath))
            {
                TestInfra.DeleteDb(dbPath);
            }
        }
    }

    private sealed class StaticHandler(string body) : HttpMessageHandler
    {
        private readonly List<HttpResponseMessage> _created = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body),
            };
            lock (_created)
            {
                _created.Add(response);
            }
            return Task.FromResult(response);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                lock (_created)
                {
                    foreach (var response in _created)
                    {
                        response.Dispose();
                    }
                    _created.Clear();
                }
            }
            base.Dispose(disposing);
        }
    }

    private sealed class StaticFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, true);
    }
}

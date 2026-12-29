using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using OpenWebUI.Application.Contracts;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Harness comportamental de evals do agente (SPEC-20261128-agent-evals):
/// lê cenários declarativos de <c>evals/scenarios</c>, executa a run real da
/// API contra um provider Ollama-compatível mockado e valida eventos, tools,
/// requests e workspace. O runner é NUnit — cenários reais-only ficam
/// explicitamente skipped sem contar como pass.
/// </summary>
[TestFixture, IsolateEnvironment]
[NonParallelizable]
public class AgentEvalHarnessTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private string _dbPath = null!;
    private string _mockBase = null!;
    private HttpListener _mock = null!;
    private CancellationTokenSource _mockCts = null!;
    private readonly ConcurrentBag<string> _chatBodies = new();
    private volatile EvalScenario? _active;

    [OneTimeSetUp]
    public async Task OneTimeSetUp()
    {
        _dbPath = Path.Join(Path.GetTempPath(), $"openwebui-evals-{Guid.NewGuid():N}.db");
        Environment.SetEnvironmentVariable("ConnectionStrings__Default", $"Data Source={_dbPath}");
        Environment.SetEnvironmentVariable("Providers__MaxAttempts", "1");
        _factory = new WebApplicationFactory<Program>();
        _client = _factory.CreateClient();
        _mockBase = StartMock();

        var auth = await SignUpAsync();
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", auth.Token);
        var conn = await _client.PostAsJsonAsync(
            "/api/v1/configs/connections", new ConnectionsConfig([_mockBase], [], []));
        Assert.That(conn.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await conn.Content.ReadAsStringAsync());
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _mockCts.Cancel();
        _mock.Stop();
        _client.Dispose();
        _factory.Dispose();
        TestInfra.DeleteDb(_dbPath);
    }

    private static IEnumerable<TestCaseData> Scenarios()
    {
        var dir = FindScenarioDir();
        foreach (var file in Directory.GetFiles(dir, "*.eval.json").OrderBy(f => f))
        {
            var scenario = JsonSerializer.Deserialize<EvalScenario>(
                File.ReadAllText(file), JsonOptions())!;
            yield return new TestCaseData(scenario).SetName(scenario.Id);
        }
    }

    [TestCaseSource(nameof(Scenarios))]
    [NonParallelizable]
    [CancelAfter(120_000)]
    public async Task Scenario_Eval(EvalScenario scenario)
    {
        if (scenario.RealOnly)
        {
            Assert.Ignore("cenário real-only — provider real opt-in não configurado");
        }

        _chatBodies.Clear();
        _active = scenario;
        try
        {
            var chat = await CreateChatAsync(scenario);
            if (!string.IsNullOrWhiteSpace(scenario.ApprovalPreset))
            {
                await PatchChatAsync(chat.Id, new ChatPatchRequest(scenario.ApprovalPreset));
            }
            if (!string.IsNullOrWhiteSpace(scenario.Mode))
            {
                await PatchChatAsync(chat.Id, new ChatPatchRequest(null, Mode: scenario.Mode));
            }

            var run = await EnqueueAsync(chat.Id, scenario);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(75));
            var transcript = await ConsumeAsync(chat.Id, run.Id, scenario, cts.Token);
            AssertScenario(scenario, transcript);
        }
        finally
        {
            _active = null;
        }
    }

    /// <summary>Covers RF-006 REV-1b: finalJson exige objeto JSON puro e campos obrigatórios.</summary>
    [Test]
    public void FinalJsonAssertion_RejeitaMarkdownEExigeCampos()
    {
        const string valid = """
            {"summary":"ok","findings":[],"coverage":"full","residualRisk":"none"}
            """;

        var expect = new EvalExpect
        {
            FinalJson = ["summary", "findings", "coverage", "residualRisk"],
            RequireCompleted = false,
        };

        using (Assert.EnterMultipleScope())
        {
            Assert.That(expect.RequireCompleted, Is.False);
            Assert.DoesNotThrow(() => AssertFinalJson(valid, expect.FinalJson));
            Assert.Throws<AssertionException>(() => AssertFinalJson(
                "```json\n" + valid + "\n```", ["summary"]));
            Assert.Throws<AssertionException>(() => AssertFinalJson(
                valid, ["summary", "missing"]));
            Assert.Throws<AssertionException>(() => AssertFinalJson(
                "[]", ["summary"]));
        }
    }

    private void AssertScenario(EvalScenario s, EvalTranscript t)
    {
        var exp = s.Expect;
        foreach (var tool in exp.ToolsCalled)
        {
            Assert.That(t.ToolCalls, Does.Contain(tool),
                $"tool esperada não chamada: {tool}\n{string.Join('\n', t.Events)}");
        }
        foreach (var tool in exp.ToolsNotCalled)
        {
            Assert.That(t.ToolCalls, Does.Not.Contain(tool),
                $"tool proibida chamada: {tool}");
        }
        foreach (var ev in exp.Events)
        {
            Assert.That(t.Events.Any(x => x.StartsWith(ev + ":", StringComparison.Ordinal)), Is.True,
                $"evento esperado ausente: {ev}");
        }
        foreach (var ev in exp.NoEvents)
        {
            Assert.That(t.Events.Any(x => x.StartsWith(ev + ":", StringComparison.Ordinal)), Is.False,
                $"evento proibido presente: {ev}");
        }
        foreach (var text in exp.FinalContains)
        {
            Assert.That(t.Content.ToString(), Does.Contain(text));
        }
        foreach (var text in exp.RequestContains)
        {
            Assert.That(_chatBodies.Any(b => b.Contains(text, StringComparison.Ordinal)), Is.True,
                $"request não contém texto esperado: {text}");
        }
        foreach (var text in exp.RequestNotContains)
        {
            Assert.That(_chatBodies.Any(b => b.Contains(text, StringComparison.Ordinal)), Is.False,
                $"request contém texto proibido: {text}");
        }
        foreach (var tool in exp.RequestToolsAbsent)
        {
            var offenders = BodiesOffering(tool).ToList();
            Assert.That(offenders, Is.Empty,
                $"tool proibida foi oferecida ao provider: {tool}");
        }
        if (exp.FinalJson.Length > 0)
        {
            AssertFinalJson(t.Content.ToString(), exp.FinalJson);
        }
        if (exp.RequireCompleted)
        {
            Assert.That(t.Completed, Is.True,
                "run não completou\n" + string.Join('\n', t.Events.TakeLast(12)));
        }
    }

    private IEnumerable<string> BodiesOffering(string forbidden)
    {
        foreach (var body in _chatBodies)
        {
            if (OfferedToolNames(body).Contains(forbidden, StringComparer.OrdinalIgnoreCase))
            {
                yield return body;
            }
        }
    }

    private static IEnumerable<string> OfferedToolNames(string body)
    {
        JsonDocument? doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            yield break;
        }
        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("tools", out var tools)
                || tools.ValueKind != JsonValueKind.Array)
            {
                yield break;
            }
            foreach (var tool in tools.EnumerateArray())
            {
                var name = ExtractWireToolName(tool);
                if (name is not null)
                {
                    yield return name;
                }
            }
        }
    }

    private static string? ExtractWireToolName(JsonElement tool)
    {
        if (tool.ValueKind == JsonValueKind.String)
        {
            return tool.GetString();
        }
        if (tool.ValueKind != JsonValueKind.Object)
        {
            return null;
        }
        if (tool.TryGetProperty("function", out var function)
            && function.ValueKind == JsonValueKind.Object
            && function.TryGetProperty("name", out var functionName)
            && functionName.ValueKind == JsonValueKind.String)
        {
            return functionName.GetString();
        }
        return tool.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String
            ? name.GetString()
            : null;
    }

    private static void AssertFinalJson(string content, string[] requiredProperties)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(content.Trim());
        }
        catch (JsonException ex)
        {
            Assert.Fail($"resposta final não é JSON puro: {ex.Message}\n{content}");
            return;
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                Assert.Fail("resposta final JSON deve ser um objeto");
                return;
            }
            foreach (var property in requiredProperties)
            {
                if (!doc.RootElement.TryGetProperty(property, out _))
                {
                    Assert.Fail($"resposta final JSON não contém propriedade obrigatória: {property}");
                }
            }
        }
    }

    private async Task<ChatResponse> CreateChatAsync(EvalScenario s)
    {
        var created = await _client.PostAsJsonAsync(
            "/api/v1/chats/", new ChatUpsertRequest($"eval {s.Id}", ["fake:1"], []));
        Assert.That(created.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await created.Content.ReadAsStringAsync());
        return (await created.Content.ReadFromJsonAsync<ChatResponse>())!;
    }

    private async Task PatchChatAsync(string chatId, ChatPatchRequest request)
    {
        var resp = await _client.PatchAsJsonAsync($"/api/v1/chats/{chatId}", request);
        Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.OK),
            await resp.Content.ReadAsStringAsync());
    }

    private async Task<ChatRunResponse> EnqueueAsync(string chatId, EvalScenario s)
    {
        var resp = await _client.PostAsJsonAsync(
            $"/api/v1/chats/{chatId}/messages",
            new EnqueueChatRunRequest(
                s.UserPrompt, "fake:1", ToolIds: s.Tools,
                Command: s.Command, CommandArgs: s.CommandArgs));
        Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await resp.Content.ReadAsStringAsync());
        return (await resp.Content.ReadFromJsonAsync<ChatRunResponse>())!;
    }

    private async Task<EvalTranscript> ConsumeAsync(
        string chatId, string runId, EvalScenario s, CancellationToken ct)
    {
        var t = new EvalTranscript();
        using var req = new HttpRequestMessage(
            HttpMethod.Get, $"/api/v1/chats/{chatId}/runs/{runId}/stream?lastSeq=0");
        using var resp = await _client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
        Assert.That(resp.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var stream = await resp.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var pending = "data";
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                pending = line["event:".Length..].Trim();
                continue;
            }
            if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
            var payload = line["data:".Length..].Trim();
            if (payload == "[DONE]") break;
            t.Events.Add($"{pending}: {payload}");
            try
            {
                using var doc = JsonDocument.Parse(payload);
                var root = doc.RootElement;
                if (pending == "tool_call" && root.TryGetProperty("name", out var n))
                {
                    t.ToolCalls.Add(n.GetString() ?? "?");
                }
                if (pending == "status"
                    && ((root.TryGetProperty("phase", out var p) && p.GetString() == "completed")
                        || (root.TryGetProperty("status", out var st) && st.GetString() == "completed")))
                {
                    t.Completed = true;
                }
                if (pending == "data" && root.TryGetProperty("choices", out var choices)
                    && choices.GetArrayLength() > 0)
                {
                    var delta = choices[0].GetProperty("delta");
                    if (delta.TryGetProperty("content", out var c))
                    {
                        t.Content.Append(c.GetString());
                    }
                }
                if ((pending is "approval_asked" or "question_asked") && s.AutoApprove)
                {
                    var callId = root.GetProperty("callId").GetString()!;
                    var decide = await _client.PostAsJsonAsync(
                        $"/api/v1/chats/{chatId}/runs/{runId}/approvals/{callId}",
                        new RunApprovalDecisionRequest(s.ApprovalDecision, false, "eval"), ct);
                    Assert.That(decide.StatusCode, Is.EqualTo(HttpStatusCode.OK));
                }
            }
            catch (JsonException)
            {
                // Payload truncado/parcial não é assertion input.
            }
            if (t.Completed || ExpectedEventsSeen(s, t)) break;
            pending = "data";
        }
        return t;
    }

    private static bool ExpectedEventsSeen(EvalScenario s, EvalTranscript t) =>
        s.Expect.Events.Length > 0
        && s.Expect.Events.All(ev => t.Events.Any(x => x.StartsWith(ev + ":", StringComparison.Ordinal)))
        && !s.Expect.RequireCompleted;

    private async Task<AuthResponse> SignUpAsync()
    {
        var response = await _client.PostAsJsonAsync(
            "/api/v1/auths/signup", new SignUpRequest("Eval", "eval@test.local", "senha123"));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return (await response.Content.ReadFromJsonAsync<AuthResponse>())!;
    }

    private string StartMock()
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var port = Random.Shared.Next(40000, 60000);
            _mock = new HttpListener();
            _mock.Prefixes.Add($"http://localhost:{port}/");
            try
            {
                _mock.Start();
                break;
            }
            catch (HttpListenerException)
            {
                _mock.Close();
            }
        }
        if (!_mock.IsListening) throw new InvalidOperationException("Sem porta para mock.");
        _mockCts = new CancellationTokenSource();
        _ = Task.Run(() => MockLoopAsync(_mockCts.Token));
        return $"http://localhost:{((_mock.Prefixes.First().Split(':')[2]).Trim('/'))}";
    }

    private async Task MockLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _mock.GetContextAsync(); }
            catch (HttpListenerException) { return; }
            catch (ObjectDisposedException) { return; }
            var body = string.Empty;
            if (ctx.Request.HasEntityBody)
            {
                using var sr = new StreamReader(ctx.Request.InputStream);
                body = await sr.ReadToEndAsync(ct);
            }
            var path = ctx.Request.Url!.AbsolutePath;
            string json;
            if (path == "/api/tags")
            {
                json = "{\"models\":[{\"model\":\"fake:1\",\"name\":\"fake:1\"}]}";
            }
            else if (path == "/api/chat")
            {
                var active = _active;
                if (active?.Command is null || BodyContainsCommandArgs(body, active))
                {
                    _chatBodies.Add(body);
                }
                // Advisor/instinct extraction e outros pós-processamentos não
                // carregam tools; responder texto final evita que consumam o
                // script da run ou disparem tools em background.
                json = !body.Contains("\"tools\"", StringComparison.Ordinal)
                    ? "{\"message\":{\"role\":\"assistant\",\"content\":\"resposta auxiliar\"}}"
                    : CompletionJson(body, active);
            }
            else
            {
                ctx.Response.StatusCode = 404;
                ctx.Response.Close();
                continue;
            }
            var bytes = Encoding.UTF8.GetBytes(json);
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(bytes, ct);
            ctx.Response.Close();
        }
    }

    private static bool BodyContainsCommandArgs(string body, EvalScenario scenario)
    {
        if (string.IsNullOrEmpty(scenario.CommandArgs))
        {
            return true;
        }
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("messages", out var messages)
                || messages.ValueKind != JsonValueKind.Array)
            {
                return false;
            }
            foreach (var message in messages.EnumerateArray())
            {
                if (message.TryGetProperty("content", out var content)
                    && content.ValueKind == JsonValueKind.String
                    && content.GetString()?.Contains(
                        scenario.CommandArgs, StringComparison.Ordinal) == true)
                {
                    return true;
                }
            }
        }
        catch (JsonException)
        {
            return false;
        }
        return false;
    }

    private static string CompletionJson(string requestBody, EvalScenario? scenario)
    {
        var s = scenario ?? new EvalScenario();
        var afterTool = requestBody.Contains("\"tool_call_id\"", StringComparison.Ordinal);
        var step = s.MockModel.Script.FirstOrDefault(x =>
            string.Equals(x.When, afterTool ? "afterTool" : "initial", StringComparison.OrdinalIgnoreCase))
            ?? new EvalStep { Content = "resposta final" };
        var calls = step.ToolCalls is { Length: > 0 } ? step.ToolCalls
            : step.ToolCall is not null ? [step.ToolCall] : [];
        if (calls.Length == 0)
        {
            return JsonSerializer.Serialize(new
            {
                message = new { role = "assistant", content = step.Content ?? "resposta final" }
            });
        }
        return JsonSerializer.Serialize(new
        {
            message = new
            {
                role = "assistant",
                content = step.Content ?? string.Empty,
                tool_calls = calls.Select((call, index) => new
                {
                    id = string.IsNullOrWhiteSpace(call.Id) ? $"call-eval-{index}" : call.Id,
                    function = new
                    {
                        name = call.Name,
                        arguments = call.Arguments
                    }
                }).ToArray()
            }
        });
    }

    private static string FindScenarioDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Join(dir.FullName, "evals", "scenarios");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("evals/scenarios não encontrado");
    }

    private static JsonSerializerOptions JsonOptions() => new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    public sealed class EvalScenario
    {
        public string Id { get; set; } = "eval-sem-id";
        public string Category { get; set; } = "general";
        public string UserPrompt { get; set; } = "execute";
        public string? Mode { get; set; }
        public string? Command { get; set; }
        public string? CommandArgs { get; set; }
        public string? ApprovalPreset { get; set; }
        public bool AutoApprove { get; set; }
        public string ApprovalDecision { get; set; } = "approve";
        public bool RealOnly { get; set; }
        public string[] Tools { get; set; } = [];
        public EvalMock MockModel { get; set; } = new();
        public EvalExpect Expect { get; init; } = new();
    }

    public sealed class EvalMock
    {
        public EvalStep[] Script { get; set; } = [];
    }

    public sealed class EvalStep
    {
        public string When { get; set; } = "initial";
        public string? Content { get; init; }
        public EvalToolCall? ToolCall { get; set; }
        public EvalToolCall[]? ToolCalls { get; set; }
    }

    public sealed class EvalToolCall
    {
        public string Id { get; set; } = "call-eval";
        public string Name { get; set; } = string.Empty;
        public JsonElement Arguments { get; set; }
    }

    public sealed class EvalExpect
    {
        public string[] ToolsCalled { get; set; } = [];
        public string[] ToolsNotCalled { get; set; } = [];
        public string[] Events { get; set; } = [];
        public string[] NoEvents { get; set; } = [];
        public string[] FinalContains { get; set; } = [];
        public string[] RequestContains { get; set; } = [];
        public string[] RequestNotContains { get; set; } = [];
        public string[] RequestToolsAbsent { get; set; } = [];
        public string[] FinalJson { get; init; } = [];
        public bool RequireCompleted { get; init; } = true;
    }

    private sealed class EvalTranscript
    {
        public List<string> Events { get; } = [];
        public List<string> ToolCalls { get; } = [];
        public StringBuilder Content { get; } = new();
        public bool Completed { get; set; }
    }
}

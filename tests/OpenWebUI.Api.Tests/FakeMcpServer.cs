using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Server MCP fake sobre streamable HTTP: atende JSON-RPC 2.0 com
/// <c>initialize</c>, <c>tools/list</c> e <c>tools/call</c>. Exige o header
/// <c>X-Token: segredo</c> para provar que headers do registro chegam ao server.
/// </summary>
internal sealed class FakeMcpServer : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly bool _toolsOnly;
    private int _resourcesListRequests;
    private int _resourcesReadRequests;
    private int _resourceTemplatesListRequests;
    private string? _lastResourceUri;
    private int _promptsListRequests;
    private int _promptsGetRequests;

    /// <summary>Quantas chamadas resources/list o server recebeu.</summary>
    public int ResourcesListRequests => Volatile.Read(ref _resourcesListRequests);

    /// <summary>Quantas chamadas resources/read o server recebeu.</summary>
    public int ResourcesReadRequests => Volatile.Read(ref _resourcesReadRequests);

    /// <summary>Quantas chamadas resources/templates/list o server recebeu.</summary>
    public int ResourceTemplatesListRequests => Volatile.Read(ref _resourceTemplatesListRequests);

    /// <summary>Última URI recebida em resources/read.</summary>
    public string? LastResourceUri => Volatile.Read(ref _lastResourceUri);

    /// <summary>Quantas chamadas prompts/list o server recebeu.</summary>
    public int PromptsListRequests => Volatile.Read(ref _promptsListRequests);

    /// <summary>Quantas chamadas prompts/get o server recebeu.</summary>
    public int PromptsGetRequests => Volatile.Read(ref _promptsGetRequests);

    /// <param name="toolsOnly">
    /// Server "capado": initialize anuncia só <c>tools</c> e os métodos
    /// resources/prompts retornam erro JSON-RPC — cobre os braços de
    /// fallback do client quando o server não tem essas capacidades.
    /// </param>
    public FakeMcpServer(bool toolsOnly = false)
    {
        _toolsOnly = toolsOnly;
        AdvertiseResources = !toolsOnly;
        AdvertisePrompts = !toolsOnly;
    }

    /// <summary>Se initialize anuncia tools nesta instância mutável de teste.</summary>
    public bool AdvertiseTools { get; set; } = true;

    /// <summary>Se initialize anuncia resources nesta instância mutável de teste.</summary>
    public bool AdvertiseResources { get; set; }

    /// <summary>Se initialize anuncia prompts nesta instância mutável de teste.</summary>
    public bool AdvertisePrompts { get; set; }

    /// <summary>Quando true, tools/list falha depois do initialize.</summary>
    public bool FailToolsList { get; set; }

    /// <summary>Quando true, resources/templates/list falha depois do initialize.</summary>
    public bool FailResourceTemplatesList { get; init; }

    /// <summary>Quando false, resources/templates/list devolve conjunto vazio.</summary>
    public bool EmitResourceTemplates { get; init; } = true;

    /// <summary>Quando true, anuncia um segundo template com o mesmo nome.</summary>
    public bool DuplicateTemplateNames { get; set; }

    /// <summary>URI template anunciado pela instância de teste.</summary>
    public string TemplateUriTemplate { get; set; } = "memo://notes/{noteId}";

    public string Url { get; private set; } = "";

    public void Start()
    {
        var port = FreePort();
        Url = $"http://127.0.0.1:{port}/mcp";
        _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        _listener.Start();
        _ = Task.Run(() => LoopAsync(_stop.Token));
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await _listener.GetContextAsync().WaitAsync(ct);
            }
            catch (Exception) when (ct.IsCancellationRequested)
            {
                return;
            }
            _ = Task.Run(() => HandleAsync(ctx), ct);
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        try
        {
            if (ctx.Request.HttpMethod != "POST")
            {
                // DELETE/GET (cleanup de sessão, standalone SSE) — aceita e encerra.
                ctx.Response.StatusCode = ctx.Request.HttpMethod == "DELETE" ? 200 : 405;
                ctx.Response.Close();
                return;
            }

            string body;
            using (var reader = new StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding))
            {
                body = await reader.ReadToEndAsync();
            }
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            var method = root.GetProperty("method").GetString() ?? "";

            // Notificações (sem id) → 202 sem corpo.
            if (!root.TryGetProperty("id", out var idProp))
            {
                ctx.Response.StatusCode = 202;
                ctx.Response.Close();
                return;
            }

            var response = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = JsonNode.Parse(idProp.GetRawText()),
            };

            if (ctx.Request.Headers["X-Token"] != "segredo")
            {
                response["error"] = new JsonObject { ["code"] = -32000, ["message"] = "unauthorized" };
            }
            else
            {
                if (method == "resources/list")
                {
                    Interlocked.Increment(ref _resourcesListRequests);
                }
                if (method == "resources/read")
                {
                    Interlocked.Increment(ref _resourcesReadRequests);
                }
                if (method == "resources/templates/list")
                {
                    Interlocked.Increment(ref _resourceTemplatesListRequests);
                }
                if (method == "prompts/list")
                {
                    Interlocked.Increment(ref _promptsListRequests);
                }
                if (method == "prompts/get")
                {
                    Interlocked.Increment(ref _promptsGetRequests);
                }

                switch (method)
                {
                    case "initialize":
                        var caps = new JsonObject
                        {
                            ["experimental"] = new JsonObject
                            {
                                ["vendor-probe"] = new JsonObject
                                {
                                    ["freeText"] = "texto livre que não pode entrar na matriz",
                                },
                            },
                        };
                        if (AdvertiseTools)
                        {
                            caps["tools"] = new JsonObject { ["listChanged"] = true };
                        }
                        if (AdvertiseResources)
                        {
                            caps["resources"] = new JsonObject { ["listChanged"] = true };
                        }
                        if (AdvertisePrompts)
                        {
                            caps["prompts"] = new JsonObject { ["listChanged"] = true };
                        }
                        response["result"] = new JsonObject
                        {
                            ["protocolVersion"] = "2025-06-18",
                            ["capabilities"] = caps,
                            ["serverInfo"] = new JsonObject { ["name"] = "fake-mcp", ["version"] = "1.0" },
                        };
                        break;
                    case "resources/list" when _toolsOnly:
                    case "resources/read" when _toolsOnly:
                    case "resources/templates/list" when _toolsOnly:
                    case "prompts/list" when _toolsOnly:
                    case "prompts/get" when _toolsOnly:
                        response["error"] = new JsonObject
                        {
                            ["code"] = -32601, ["message"] = "Method not found",
                        };
                        break;
                    case "resources/list":
                        response["result"] = new JsonObject
                        {
                            ["resources"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["uri"] = "memo://alpha", ["name"] = "alpha",
                                    ["mimeType"] = "text/plain",
                                    ["description"] = "Nota alfa",
                                },
                            },
                        };
                        break;
                    case "resources/templates/list" when FailResourceTemplatesList:
                        response["error"] = new JsonObject
                        {
                            ["code"] = -32002, ["message"] = "templates/list forced failure",
                        };
                        break;
                    case "resources/templates/list":
                        var templateArray = new JsonArray();
                        if (EmitResourceTemplates)
                        {
                            templateArray.Add(new JsonObject
                            {
                                ["uriTemplate"] = TemplateUriTemplate,
                                ["name"] = "note-by-id",
                                ["mimeType"] = "text/plain",
                                ["description"] = "Nota por id",
                            });
                            if (DuplicateTemplateNames)
                            {
                                templateArray.Add(new JsonObject
                                {
                                    ["uriTemplate"] = "memo://other/{noteId}",
                                    ["name"] = "note-by-id",
                                    ["mimeType"] = "text/plain",
                                    ["description"] = "Nome duplicado",
                                });
                            }
                        }
                        response["result"] = new JsonObject
                        {
                            ["resourceTemplates"] = templateArray,
                        };
                        break;
                    case "resources/read":
                        var resourceUri = root.GetProperty("params").GetProperty("uri").GetString();
                        Volatile.Write(ref _lastResourceUri, resourceUri);
                        response["result"] = new JsonObject
                        {
                            ["contents"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["uri"] = resourceUri,
                                    ["mimeType"] = "text/plain",
                                    ["text"] = resourceUri == "memo://long"
                                        ? new string('r', 4500)
                                        : "conteudo-do-resource",
                                },
                            },
                        };
                        break;
                    case "prompts/list":
                        response["result"] = new JsonObject
                        {
                            ["prompts"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["name"] = "revisao",
                                    ["description"] = "Revisão guiada",
                                    ["arguments"] = new JsonArray
                                    {
                                        new JsonObject
                                        {
                                            ["name"] = "arquivo",
                                            ["description"] = "Alvo",
                                            ["required"] = true,
                                        },
                                    },
                                },
                            },
                        };
                        break;
                    case "prompts/get":
                        var arg = root.GetProperty("params")
                            .TryGetProperty("arguments", out var pa)
                            && pa.TryGetProperty("arquivo", out var av)
                            ? av.GetString()
                            : "";
                        response["result"] = new JsonObject
                        {
                            ["messages"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["role"] = "user",
                                    ["content"] = new JsonObject
                                    {
                                        ["type"] = "text",
                                        ["text"] = $"revise:{arg}",
                                    },
                                },
                            },
                        };
                        break;
                    case "tools/list" when FailToolsList:
                        response["error"] = new JsonObject
                        {
                            ["code"] = -32001, ["message"] = "tools/list forced failure",
                        };
                        break;
                    case "tools/list":
                        response["result"] = new JsonObject
                        {
                            ["tools"] = new JsonArray
                            {
                                new JsonObject
                                {
                                    ["name"] = "echo",
                                    ["description"] = "Repete o texto",
                                    ["inputSchema"] = new JsonObject
                                    {
                                        ["type"] = "object",
                                        ["properties"] = new JsonObject
                                        {
                                            ["msg"] = new JsonObject { ["type"] = "string" },
                                        },
                                        ["required"] = new JsonArray("msg"),
                                    },
                                },
                                new JsonObject
                                {
                                    ["name"] = "boom",
                                    ["description"] = "Sempre falha",
                                    ["inputSchema"] = new JsonObject
                                    {
                                        ["type"] = "object", ["properties"] = new JsonObject(),
                                    },
                                },
                                new JsonObject
                                {
                                    ["name"] = "long",
                                    ["description"] = "Texto grande",
                                    ["inputSchema"] = new JsonObject
                                    {
                                        ["type"] = "object", ["properties"] = new JsonObject(),
                                    },
                                },
                                new JsonObject
                                {
                                    ["name"] = "mixed",
                                    ["description"] = "Conteúdo misto",
                                    ["inputSchema"] = new JsonObject
                                    {
                                        ["type"] = "object", ["properties"] = new JsonObject(),
                                    },
                                },
                            },
                        };
                        break;
                    case "tools/call":
                        response["result"] = CallTool(root.GetProperty("params"));
                        break;
                    default:
                        response["error"] = new JsonObject
                        {
                            ["code"] = -32601, ["message"] = $"method {method} not found",
                        };
                        break;
                }
            }

            var bytes = Encoding.UTF8.GetBytes(response.ToJsonString());
            ctx.Response.ContentType = "application/json";
            ctx.Response.ContentLength64 = bytes.Length;
            await ctx.Response.OutputStream.WriteAsync(bytes);
            ctx.Response.Close();
        }
        catch (HttpListenerException) { /* cliente desconectou — ignora */ }
        catch (IOException) { /* cliente desconectou — ignora */ }
        catch (ObjectDisposedException) { /* listener parou */ }
    }

    private static JsonObject CallTool(JsonElement p)
    {
        var name = p.GetProperty("name").GetString() ?? "";
        var msg = p.TryGetProperty("arguments", out var args)
            && args.TryGetProperty("msg", out var m)
            ? m.GetString() ?? ""
            : "";
        if (name == "mixed")
        {
            var mode = p.TryGetProperty("arguments", out var mixedArgs)
                && mixedArgs.TryGetProperty("mode", out var modeEl)
                ? modeEl.GetString() ?? ""
                : "";
            if (mode == "structured_only")
            {
                return new JsonObject
                {
                    ["content"] = new JsonArray(),
                    ["structuredContent"] = new JsonObject
                    {
                        ["answer"] = "somente-estruturado",
                        ["count"] = 1,
                    },
                    ["isError"] = false,
                };
            }

            if (mode == "future")
            {
                return new JsonObject
                {
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "future_block", ["opaque"] = "nao-expor",
                        },
                        new JsonObject
                        {
                            ["type"] = "tool_use", ["id"] = "tool-1", ["name"] = "interno",
                            ["input"] = new JsonObject { ["secret"] = "nao-expor" },
                        },
                    },
                    ["isError"] = false,
                };
            }

            if (mode == "large_structured")
            {
                return new JsonObject
                {
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = new string('s', 5000) },
                    },
                    ["structuredContent"] = new JsonObject
                    {
                        ["answer"] = "estruturado",
                        ["count"] = 1,
                    },
                    ["isError"] = false,
                };
            }

            if (mode == "invalid_base64")
            {
                return new JsonObject
                {
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "image", ["mimeType"] = "image/png", ["data"] = "!!!",
                        },
                        new JsonObject
                        {
                            ["type"] = "resource",
                            ["resource"] = new JsonObject
                            {
                                ["uri"] = "memo://bad-blob",
                                ["mimeType"] = "application/octet-stream", ["blob"] = "!!!",
                            },
                        },
                    },
                    ["isError"] = false,
                };
            }

            if (mode == "large_many")
            {
                var many = new JsonArray();
                for (var i = 0; i < 70; i++)
                {
                    many.Add(new JsonObject { ["type"] = "text", ["text"] = $"linha-{i}" });
                }
                return new JsonObject
                {
                    ["content"] = many,
                    ["structuredContent"] = new JsonObject
                    {
                        ["payload"] = new string('z', 17 * 1024),
                    },
                    ["isError"] = false,
                };
            }

            var isError = mode == "error";
            return new JsonObject
            {
                ["content"] = new JsonArray
                {
                    JsonValue.Create("ruído"),
                    new JsonObject { ["type"] = "text", ["text"] = "inicio" },
                    new JsonObject
                    {
                        ["type"] = "image", ["mimeType"] = "image/png", ["data"] = "aGVsbG8=",
                    },
                    new JsonObject
                    {
                        ["type"] = "audio", ["mimeType"] = "audio/mpeg", ["data"] = "aGVsbG8=",
                    },
                    new JsonObject
                    {
                        ["type"] = "resource",
                        ["resource"] = new JsonObject
                        {
                            ["uri"] = "memo://embedded", ["mimeType"] = "text/plain",
                            ["text"] = "conteudo embedded",
                        },
                    },
                    new JsonObject
                    {
                        ["type"] = "resource",
                        ["resource"] = new JsonObject
                        {
                            ["uri"] = "memo://blob", ["mimeType"] = "application/octet-stream",
                            ["blob"] = "aGVsbG8=",
                        },
                    },
                    new JsonObject
                    {
                        ["type"] = "resource_link", ["uri"] = "memo://linked",
                        ["name"] = "linked", ["mimeType"] = "text/plain",
                    },
                },
                ["structuredContent"] = new JsonObject
                {
                    ["answer"] = "ok",
                    ["count"] = 2,
                },
                ["isError"] = isError,
            };
        }

        var text = name switch
        {
            "echo" => $"echo:{msg}",
            "boom" => msg == "long" ? new string('e', 5000) : "kaboom",
            "long" => new string('x', 5000),
            _ => "unknown tool",
        };
        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
            ["isError"] = name == "boom",
        };
    }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        _listener.Close();
        _stop.Dispose();
    }
}

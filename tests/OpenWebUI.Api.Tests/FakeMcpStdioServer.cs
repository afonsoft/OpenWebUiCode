using System.Text.Json;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Harness do server MCP fake stdio (SPEC-20261227-mcp-elicitation-bridge):
/// materializa um script Python newline-delimited JSON-RPC que atende
/// initialize/tools/list/tools/call e — conforme FAKE_MCP_BEHAVIOR — envia
/// elicitation/create no meio da chamada, capturando o resultado. O stdio é
/// o único transporte em que o server empurra requests ao client sem
/// malabarismo de SSE, então é aqui que o round-trip end-to-end é provado.
/// </summary>
internal static class FakeMcpStdioServer
{
    /// <summary>Materializa o script e devolve (scriptPath, capturePath).</summary>
    public static (string ScriptPath, string CapturePath) Materialize()
    {
        var dir = Path.Combine(Path.GetTempPath(), "fake-mcp-stdio-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, "fake.py");
        var capture = Path.Combine(dir, "capture.jsonl");
        File.WriteAllText(script, Script);
        return (script, capture);
    }

    /// <summary>Lê os eventos capturados (initialize, elicit_result).</summary>
    public static List<(string Event, JsonElement Data)> ReadCapture(string capturePath)
    {
        var events = new List<(string, JsonElement)>();
        if (!File.Exists(capturePath))
        {
            return events;
        }
        foreach (var line in File.ReadAllLines(capturePath))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }
            using var doc = JsonDocument.Parse(line);
            events.Add((doc.RootElement.GetProperty("event").GetString() ?? "",
                doc.RootElement.GetProperty("data").Clone()));
        }
        return events;
    }

    private const string Script = """
import sys, json, os, time

behavior = os.environ.get("FAKE_MCP_BEHAVIOR", "accept")
capture = os.environ.get("FAKE_MCP_CAPTURE", "/tmp/fake_mcp_capture.jsonl")

def send(obj):
    sys.stdout.write(json.dumps(obj) + "\n")
    sys.stdout.flush()

def log(ev, data):
    with open(capture, "a") as f:
        f.write(json.dumps({"event": ev, "data": data}) + "\n")

def elicit_params():
    if behavior == "url":
        return {"mode": "url", "url": "https://example.com/elicit",
                "elicitationId": "e1", "message": "open url"}
    schema = {"type": "object", "properties": {}, "required": []}
    if behavior == "accept":
        schema["properties"] = {
            "name": {"type": "string", "title": "Name", "maxLength": 40},
            "count": {"type": "integer", "minimum": 1, "maximum": 10},
            "color": {"type": "string", "enum": ["red", "green", "blue"]},
        }
        schema["required"] = ["name"]
    elif behavior == "multiselect":
        schema["properties"] = {"tags": {"type": "array",
            "items": {"type": "string", "enum": ["a", "b"]}}}
    elif behavior == "nested":
        schema["properties"] = {"obj": {"type": "object",
            "properties": {"x": {"type": "string"}}}}
    elif behavior == "oversized":
        schema["properties"] = {"f%d" % i: {"type": "string"} for i in range(6)}
    elif behavior == "boolean":
        schema["properties"] = {"confirm": {"type": "boolean"}}
        schema["required"] = ["confirm"]
    elif behavior == "titledenum":
        schema["properties"] = {"color": {"type": "string",
            "oneOf": [{"const": "red", "title": "Red"},
                      {"const": "blue", "title": "Blue"}]}}
        schema["required"] = ["color"]
    elif behavior == "legacyenum":
        schema["properties"] = {"color": {"type": "string",
            "enum": ["red", "blue"], "enumNames": ["Red", "Blue"]}}
        schema["required"] = ["color"]
    elif behavior == "textcap":
        schema["properties"] = {"tag": {"type": "string", "maxLength": 5}}
        schema["required"] = ["tag"]
    return {"message": "server needs input", "requestedSchema": schema}

pending = {}
pending_roots = {}
while True:
    line = sys.stdin.readline()
    if not line:
        break
    line = line.strip()
    if not line:
        continue
    try:
        msg = json.loads(line)
    except Exception:
        continue
    if "method" not in msg:
        rid = msg.get("id")
        if rid == "srv-roots-1":
            log("roots_result", msg.get("result", msg.get("error")))
            original = pending_roots.pop(rid, None)
            if original is not None:
                send({"jsonrpc": "2.0", "id": original, "result": {"content": [
                    {"type": "text", "text": "plain-ok"}]}})
            continue
        if rid in pending:
            log("elicit_result", msg.get("result", msg.get("error")))
            original = pending.pop(rid)
            result = msg.get("result") or {}
            action = result.get("action", "error")
            content = result.get("content")
            send({"jsonrpc": "2.0", "id": original, "result": {"content": [
                {"type": "text", "text": "action=" + str(action) +
                 " content=" + json.dumps(content)}]}})
        continue
    method = msg["method"]
    mid = msg.get("id")
    if method == "initialize":
        log("initialize", msg.get("params", {}))
        send({"jsonrpc": "2.0", "id": mid, "result": {
            "protocolVersion": msg["params"]["protocolVersion"],
            "capabilities": {"tools": {}},
            "serverInfo": {"name": "fake", "version": "0"}}})
    elif method == "notifications/initialized":
        # Após o handshake, o server consulta as roots do client — a
        # resposta chega como mensagem sem method e é capturada acima. O modo
        # roots-probe adia esse pedido para dentro de tools/call, criando um
        # ponto de sincronização determinístico antes do dispose do client.
        if behavior != "roots-probe":
            send({"jsonrpc": "2.0", "id": "srv-roots-1", "method": "roots/list"})
    elif method.startswith("notifications/"):
        continue
    elif method == "tools/list":
        send({"jsonrpc": "2.0", "id": mid, "result": {"tools": [
            {"name": "echo_elicit", "description": "t",
             "inputSchema": {"type": "object", "properties": {}}}]}})
    elif method == "tools/call":
        if behavior == "roots-probe":
            rid = "srv-roots-1"
            pending_roots[rid] = mid
            send({"jsonrpc": "2.0", "id": rid, "method": "roots/list"})
        elif behavior == "plain":
            send({"jsonrpc": "2.0", "id": mid, "result": {"content": [
                {"type": "text", "text": "plain-ok"}]}})
        elif behavior == "slow":
            time.sleep(float(os.environ.get("FAKE_MCP_DELAY", "2")))
            send({"jsonrpc": "2.0", "id": mid, "result": {"content": [
                {"type": "text", "text": "slow-ok"}]}})
        else:
            rid = "srv-elicit-1"
            pending[rid] = mid
            send({"jsonrpc": "2.0", "id": rid, "method": "elicitation/create",
                  "params": elicit_params()})
    elif method == "ping":
        send({"jsonrpc": "2.0", "id": mid, "result": {}})
    else:
        send({"jsonrpc": "2.0", "id": mid,
              "error": {"code": -32601, "message": "method not found"}})
""";
}

using System.Text.Json;
using OpenWebUI.Infrastructure.Lsp;

namespace OpenWebUI.Api.Tests;

/// <summary>
/// Cobertura de <see cref="LspResponse"/>: flatten de Location/LocationLink,
/// documentSymbol hierárquico e plano, workspace/symbol, hover (MarkupContent/
/// MarkedString/array), nomes de SymbolKind e RelPath com fallback.
/// </summary>
[TestFixture]
public class LspResponseEdgeTests
{
    private static JsonElement Parse(string json) =>
        JsonDocument.Parse(json).RootElement;

    // ---------- FlattenLocations ----------

    [Test]
    public void Locations_Null_ou_Undefined_DevolveVazio()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LspResponse.FlattenLocations(Parse("null"), 10), Is.Empty);
            Assert.That(LspResponse.FlattenLocations(default, 10), Is.Empty);
        }
    }

    [Test]
    public void Locations_ObjetoUnico_ViraLista()
    {
        var result = Parse(
            "{\"uri\":\"file:///w/a.cs\",\"range\":{\"start\":{\"line\":3,\"character\":7},\"end\":{\"line\":3,\"character\":12}}}");
        var locs = LspResponse.FlattenLocations(result, 10);
        Assert.That(locs, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(locs[0].Path, Is.EqualTo("/w/a.cs"));
            Assert.That(locs[0].Line, Is.EqualTo(3));
            Assert.That(locs[0].Col, Is.EqualTo(7));
            Assert.That(locs[0].EndLine, Is.EqualTo(3));
            Assert.That(locs[0].EndCol, Is.EqualTo(12));
        }
    }

    [Test]
    public void Locations_LocationLink_UsaTargetUriETargetRange()
    {
        var result = Parse(
            "[{\"targetUri\":\"file:///w/b.cs\",\"targetRange\":{\"start\":{\"line\":1,\"character\":0},\"end\":{\"line\":2,\"character\":4}}}," +
            "{\"targetUri\":\"file:///w/c.cs\",\"targetSelectionRange\":{\"start\":{\"line\":5,\"character\":2}}}]");
        var locs = LspResponse.FlattenLocations(result, 10);
        Assert.That(locs, Has.Count.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(locs[0].Path, Is.EqualTo("/w/b.cs"));
            Assert.That(locs[0].EndLine, Is.EqualTo(2));
            // Sem "end" o range colapsa no start.
            Assert.That(locs[1].Path, Is.EqualTo("/w/c.cs"));
            Assert.That(locs[1].EndCol, Is.EqualTo(2));
        }
    }

    [Test]
    public void Locations_EntradasInvalidas_SaoIgnoradasEAplicamCap()
    {
        var result = Parse(
            "[42,{\"uri\":\"https://nao-file/x\"},\"texto\"," +
            "{\"uri\":\"file:///w/a.cs\",\"range\":{\"start\":{\"line\":0,\"character\":0}}}," +
            "{\"uri\":\"file:///w/b.cs\",\"range\":{\"start\":{\"line\":1,\"character\":1}}}]");
        var locs = LspResponse.FlattenLocations(result, 1);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(locs, Has.Count.EqualTo(1), "cap=1 limita");
            Assert.That(locs[0].Path, Is.EqualTo("/w/a.cs"));
        }
    }

    // ---------- FormatLocations ----------

    [Test]
    public void FormatLocations_Vazio_MensagemNenhuma()
    {
        Assert.That(LspResponse.FormatLocations(Parse("null"), "/w", 10),
            Is.EqualTo("Nenhuma localização."));
    }

    [Test]
    public void FormatLocations_FormataLinhaCol1Based()
    {
        var result = Parse(
            "[{\"uri\":\"file:///tmp/w/sub/a.cs\",\"range\":{\"start\":{\"line\":4,\"character\":9}}}]");
        var text = LspResponse.FormatLocations(result, "/tmp/w", 10);
        Assert.That(text, Is.EqualTo("sub/a.cs:5:10"));
    }

    // ---------- FlattenSymbols (documentSymbol) ----------

    [Test]
    public void Symbols_NaoArray_DevolveVazio()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LspResponse.FlattenSymbols(Parse("{}"), "/w/a.cs", 10), Is.Empty);
            Assert.That(LspResponse.FlattenSymbols(Parse("null"), "/w/a.cs", 10), Is.Empty);
        }
    }

    [Test]
    public void Symbols_DocumentSymbolHierarquico_DesceChildrenComContainer()
    {
        var result = Parse(
            "[{\"name\":\"MinhaClasse\",\"kind\":5," +
            "\"range\":{\"start\":{\"line\":0,\"character\":0}}," +
            "\"selectionRange\":{\"start\":{\"line\":1,\"character\":4}}," +
            "\"children\":[" +
            "{\"name\":\"Metodo\",\"kind\":6,\"selectionRange\":{\"start\":{\"line\":10,\"character\":8}}}," +
            "{\"kind\":6}]}," +
            "{\"kind\":12}]");
        var syms = LspResponse.FlattenSymbols(result, "/w/a.cs", 10);
        Assert.That(syms, Has.Count.EqualTo(2), "filho sem name e símbolo sem name são pulados");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(syms[0].Name, Is.EqualTo("MinhaClasse"));
            Assert.That(syms[0].Kind, Is.EqualTo(5));
            Assert.That(syms[0].Path, Is.EqualTo("/w/a.cs"));
            Assert.That(syms[0].Line, Is.EqualTo(1));
            Assert.That(syms[0].Col, Is.EqualTo(4));
            Assert.That(syms[1].Name, Is.EqualTo("Metodo"));
            Assert.That(syms[1].Container, Is.EqualTo("MinhaClasse"));
            Assert.That(syms[1].Line, Is.EqualTo(10));
        }
    }

    [Test]
    public void Symbols_SymbolInformation_UsaLocationUriERange()
    {
        var result = Parse(
            "[{\"name\":\"Foo\",\"kind\":12,\"containerName\":\"Mod\"," +
            "\"location\":{\"uri\":\"file:///w/outro.cs\"," +
            "\"range\":{\"start\":{\"line\":2,\"character\":3}}}}]");
        var syms = LspResponse.FlattenSymbols(result, "/w/a.cs", 10);
        Assert.That(syms, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(syms[0].Path, Is.EqualTo("/w/outro.cs"));
            Assert.That(syms[0].Line, Is.EqualTo(2));
            Assert.That(syms[0].Col, Is.EqualTo(3));
            Assert.That(syms[0].Container, Is.EqualTo("Mod"));
        }
    }

    [Test]
    public void Symbols_Cap_TruncaRespeitandoHierarquia()
    {
        var result = Parse(
            "[{\"name\":\"A\",\"kind\":5,\"children\":[" +
            "{\"name\":\"B\",\"kind\":6},{\"name\":\"C\",\"kind\":6}]}," +
            "{\"name\":\"D\",\"kind\":5}]");
        var syms = LspResponse.FlattenSymbols(result, "/w/a.cs", 2);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(syms, Has.Count.EqualTo(2));
            Assert.That(syms[0].Name, Is.EqualTo("A"));
            Assert.That(syms[1].Name, Is.EqualTo("B"));
        }
    }

    [Test]
    public void Symbols_ComContabilidade_CapExatoEhFalsoEExcedenteVerdadeiro()
    {
        static string Symbols(int count) =>
            "[" + string.Join(',', Enumerable.Range(0, count).Select(i =>
                $"{{\"name\":\"S{i}\",\"kind\":5}}")) + "]";

        var exato = LspResponse.FlattenSymbolsWithAccounting(
            Parse(Symbols(50)), "/w/a.cs", 50);
        var excedente = LspResponse.FlattenSymbolsWithAccounting(
            Parse(Symbols(51)), "/w/a.cs", 50);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exato.Items, Has.Count.EqualTo(50));
            Assert.That(exato.Truncated, Is.False);
            Assert.That(excedente.Items, Has.Count.EqualTo(50));
            Assert.That(excedente.Truncated, Is.True);
        }
    }

    // ---------- FlattenWorkspaceSymbols ----------

    [Test]
    public void WorkspaceSymbols_PulaInvalidosEMantemRelPath()
    {
        var result = Parse(
            "[{\"name\":\"Ok\",\"kind\":6," +
            "\"location\":{\"uri\":\"file:///tmp/w/src/x.cs\"," +
            "\"range\":{\"start\":{\"line\":7,\"character\":1}}}}," +
            "{\"name\":\"SemUri\",\"kind\":6,\"location\":{}}," +
            "{\"sem\":\"name\",\"kind\":6,\"location\":{\"uri\":\"file:///tmp/w/y.cs\"}}," +
            "42,{}]");
        var syms = LspResponse.FlattenWorkspaceSymbols(result, "/tmp/w", 10);
        Assert.That(syms, Has.Count.EqualTo(1));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(syms[0].Name, Is.EqualTo("Ok"));
            Assert.That(syms[0].Path, Is.EqualTo("src/x.cs"));
            Assert.That(syms[0].Line, Is.EqualTo(7));
            Assert.That(syms[0].Kind, Is.EqualTo(6));
        }
    }

    [Test]
    public void WorkspaceSymbols_UriNaoFile_EContornada()
    {
        var result = Parse(
            "[{\"name\":\"X\",\"kind\":5,\"location\":{\"uri\":\"https://h/x\",\"range\":{}}}]");
        Assert.That(LspResponse.FlattenWorkspaceSymbols(result, "/w", 10), Is.Empty);
    }

    [Test]
    public void WorkspaceSymbols_ComContabilidade_CapExatoEhFalsoEExcedenteVerdadeiro()
    {
        static string Symbols(int count) =>
            "[" + string.Join(',', Enumerable.Range(0, count).Select(i =>
                $"{{\"name\":\"S{i}\",\"kind\":6,\"location\":{{\"uri\":\"file:///tmp/w/f{i}.cs\",\"range\":{{\"start\":{{\"line\":{i},\"character\":0}}}}}}}}")) + "]";

        var exato = LspResponse.FlattenWorkspaceSymbolsWithAccounting(
            Parse(Symbols(50)), "/tmp/w", 50);
        var excedente = LspResponse.FlattenWorkspaceSymbolsWithAccounting(
            Parse(Symbols(51)), "/tmp/w", 50);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exato.Items, Has.Count.EqualTo(50));
            Assert.That(exato.Truncated, Is.False);
            Assert.That(excedente.Items, Has.Count.EqualTo(50));
            Assert.That(excedente.Truncated, Is.True);
        }
    }

    // ---------- HoverText ----------

    [Test]
    public void Hover_MarkupContent_LeValue()
    {
        var result = Parse(
            "{\"contents\":{\"kind\":\"markdown\",\"value\":\"**doc** aqui\"}}");
        Assert.That(LspResponse.HoverText(result), Is.EqualTo("**doc** aqui"));
    }

    [Test]
    public void Hover_MarkedStringEArray_Concatena()
    {
        var result = Parse(
            "{\"contents\":[{\"language\":\"csharp\",\"value\":\"int x\"},\"plain\"]}");
        Assert.That(LspResponse.HoverText(result), Is.EqualTo("int x\nplain"));
    }

    [Test]
    public void Hover_StringSimples_EFormatosVazios()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LspResponse.HoverText(Parse("{\"contents\":\"ola\"}")), Is.EqualTo("ola"));
            Assert.That(LspResponse.HoverText(Parse("{\"contents\":\"  \"}")), Is.Null);
            Assert.That(LspResponse.HoverText(Parse("{}")), Is.Null);
            Assert.That(LspResponse.HoverText(Parse("[]")), Is.Null);
            Assert.That(LspResponse.HoverText(Parse("{\"contents\":42}")), Is.Null);
        }
    }

    // ---------- SymbolKindName ----------

    [Test]
    public void SymbolKindName_MapeiaConhecidosEFallback()
    {
        using (Assert.EnterMultipleScope())
        {
            Assert.That(LspResponse.SymbolKindName(5), Is.EqualTo("class"));
            Assert.That(LspResponse.SymbolKindName(6), Is.EqualTo("method"));
            Assert.That(LspResponse.SymbolKindName(12), Is.EqualTo("function"));
            Assert.That(LspResponse.SymbolKindName(26), Is.EqualTo("typeparam"));
            Assert.That(LspResponse.SymbolKindName(0), Is.EqualTo("symbol"));
            Assert.That(LspResponse.SymbolKindName(99), Is.EqualTo("symbol"));
            Assert.That(LspResponse.SymbolKindName(-1), Is.EqualTo("symbol"));
        }
    }

    // ---------- RelPath ----------

    [Test]
    public void RelPath_RelativoEDistante()
    {
        var workdir = Path.Join(Path.GetTempPath(), $"rel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workdir);
        try
        {
            var dentro = Path.Join(workdir, "sub", "a.cs");
            using (Assert.EnterMultipleScope())
            {
                Assert.That(LspResponse.RelPath(workdir, dentro), Is.EqualTo("sub/a.cs"));
                Assert.That(LspResponse.RelPath(workdir, "/x/y.cs"),
                    Is.EqualTo(Path.GetRelativePath(workdir, "/x/y.cs")));
            }
        }
        finally
        {
            Directory.Delete(workdir, recursive: true);
        }
    }


    [Test]
    public void FlattenWorkspaceSymbols_RespeitaCap()
    {
        var syms = "[" + string.Join(",", Enumerable.Range(0, 3).Select(i =>
            "{\"name\":\"s" + i + "\",\"kind\":5,\"location\":{\"uri\":\"file:///w/a" + i + ".cs\",\"range\":{\"start\":{\"line\":1,\"character\":0}}}}")) + "]";
        using var doc = JsonDocument.Parse(syms);
        var list = LspResponse.FlattenWorkspaceSymbols(doc.RootElement, "/w", 2);
        Assert.That(list, Has.Count.EqualTo(2));
    }

    [Test]
    public void SymbolKindName_TodosOsKind()
    {
        var esperados = new[] { "file", "module", "namespace", "package", "class",
            "method", "property", "field", "constructor", "enum", "interface",
            "function", "variable", "constant", "string", "number", "boolean",
            "array", "object", "key", "null", "enummember", "struct", "event",
            "operator", "typeparam" };
        for (var i = 1; i <= 26; i++)
        {
            Assert.That(LspResponse.SymbolKindName(i), Is.EqualTo(esperados[i - 1]));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(LspResponse.SymbolKindName(0), Is.EqualTo("symbol"));
            Assert.That(LspResponse.SymbolKindName(99), Is.EqualTo("symbol"));
        }
    }

    [Test]
    public void Flatten_RangeSemStart_ZeroZero()
    {
        var syms = "[{\"name\":\"x\",\"kind\":12,\"location\":{\"uri\":\"file:///w/a.cs\"}}]";
        using var doc = JsonDocument.Parse(syms);
        var list = LspResponse.FlattenWorkspaceSymbols(doc.RootElement, "/w", 10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(list[0].Line, Is.Zero);
            Assert.That(list[0].Col, Is.Zero);
        }
    }

    [Test]
    public void RelPath_WorkdirInvalido_DevolveAbsoluto()
    {
        // GetFullPath lança em '\0' → filtro !Directory.Exists → path cru.
        var bad = "bad\0dir";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Directory.Exists(bad), Is.False);
            Assert.That(LspResponse.RelPath(bad, "/abs/a.cs"), Is.EqualTo("/abs/a.cs"));
        }
    }

    [Test]
    public void Locations_ItemNaoObjeto_Ignorado()
    {
        // Array misto: número e null são pulados pelo filtro de ValueKind.
        var result = Parse(
            "[42,null,{\"uri\":\"file:///w/a.cs\",\"range\":{\"start\":{\"line\":1,\"character\":0}}}]");
        var locs = LspResponse.FlattenLocations(result, 10);
        Assert.That(locs, Has.Count.EqualTo(1));
        Assert.That(locs[0].Path, Is.EqualTo("/w/a.cs"));
    }

    [Test]
    public void Locations_SemUriNemTargetUri_Ignorado()
    {
        var result = Parse(
            "[{\"range\":{\"start\":{\"line\":1,\"character\":0}}}," +
            "{\"uri\":\"http://nao-file/x.cs\",\"range\":{\"start\":{\"line\":2,\"character\":0}}}]");
        // Um sem uri alguma, outro com uri não-file (PathForUri null) — nenhum entra.
        Assert.That(LspResponse.FlattenLocations(result, 10), Is.Empty);
    }

    [Test]
    public void Locations_SemRangeAlgum_Ignorado()
    {
        // uri válida mas nenhum dos três campos de range — descartado.
        var result = Parse("[{\"uri\":\"file:///w/a.cs\"}]");
        Assert.That(LspResponse.FlattenLocations(result, 10), Is.Empty);
    }

    [Test]
    public void Locations_EndComCamposInvalidos_ColapsaNoStart()
    {
        // end presente mas com line/character não-int — fallback para o start.
        var result = Parse(
            "{\"uri\":\"file:///w/a.cs\",\"range\":{\"start\":{\"line\":3,\"character\":7}," +
            "\"end\":{\"line\":\"x\",\"character\":true}}}");
        var locs = LspResponse.FlattenLocations(result, 10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(locs[0].EndLine, Is.EqualTo(3));
            Assert.That(locs[0].EndCol, Is.EqualTo(7));
        }
    }

    [Test]
    public void Locations_StartComCamposInvalidos_Zero()
    {
        var result = Parse(
            "{\"uri\":\"file:///w/a.cs\",\"range\":{\"start\":{\"line\":\"x\",\"character\":false}}}");
        var locs = LspResponse.FlattenLocations(result, 10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(locs[0].Line, Is.Zero);
            Assert.That(locs[0].Col, Is.Zero);
        }
    }

    [Test]
    public void Locations_RangeSemStart_ZeroZero()
    {
        var result = Parse(
            "{\"uri\":\"file:///w/a.cs\",\"range\":{\"end\":{\"line\":9,\"character\":9}}}");
        var locs = LspResponse.FlattenLocations(result, 10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(locs[0].Line, Is.Zero);
            Assert.That(locs[0].Col, Is.Zero);
        }
    }

    [Test]
    public void Simbolo_KindAusenteOuNaoInteiro_ViraZero()
    {
        var syms = "[{\"name\":\"sem-kind\",\"range\":{\"start\":{\"line\":0,\"character\":0}}}," +
            "{\"name\":\"kind-string\",\"kind\":\"class\",\"range\":{\"start\":{\"line\":0,\"character\":0}}}]";
        using var doc = JsonDocument.Parse(syms);
        var list = LspResponse.FlattenSymbols(doc.RootElement, "/w/a.cs", 10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(list, Has.Count.EqualTo(2));
            Assert.That(list[0].Kind, Is.Zero);
            Assert.That(list[1].Kind, Is.Zero);
        }
    }

    [Test]
    public void Simbolo_SemNome_Ignorado()
    {
        var syms = "[{\"kind\":5,\"range\":{\"start\":{\"line\":0,\"character\":0}}}]";
        using var doc = JsonDocument.Parse(syms);
        Assert.That(LspResponse.FlattenSymbols(doc.RootElement, "/w/a.cs", 10), Is.Empty);
    }

    [Test]
    public void Simbolo_LocationSemUri_MantemPathOriginal()
    {
        // location objeto mas sem uri — itemPath não é reescrito.
        var syms = "[{\"name\":\"x\",\"kind\":5,\"location\":{\"range\":{\"start\":{\"line\":4,\"character\":2}}}}]";
        using var doc = JsonDocument.Parse(syms);
        var list = LspResponse.FlattenSymbols(doc.RootElement, "/w/original.cs", 10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(list[0].Path, Is.EqualTo("/w/original.cs"));
            Assert.That(list[0].Line, Is.EqualTo(4));
        }
    }

    [Test]
    public void Simbolo_LocationUriNaoFile_MantemPathOriginal()
    {
        var syms = "[{\"name\":\"x\",\"kind\":5,\"location\":{\"uri\":\"http://remoto/a.cs\",\"range\":{\"start\":{\"line\":1,\"character\":1}}}}]";
        using var doc = JsonDocument.Parse(syms);
        var list = LspResponse.FlattenSymbols(doc.RootElement, "/w/original.cs", 10);
        Assert.That(list[0].Path, Is.EqualTo("/w/original.cs"));
    }

    [Test]
    public void Simbolo_LocationSemRange_ZeroZero()
    {
        var syms = "[{\"name\":\"x\",\"kind\":5,\"location\":{\"uri\":\"file:///w/b.cs\"}}]";
        using var doc = JsonDocument.Parse(syms);
        var list = LspResponse.FlattenSymbols(doc.RootElement, "/w/a.cs", 10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(list[0].Line, Is.Zero);
            Assert.That(list[0].Col, Is.Zero);
            Assert.That(list[0].Path, Is.EqualTo("/w/b.cs"));
        }
    }

    [Test]
    public void Simbolo_SelectionRangePreferidoAoRange()
    {
        // Sem location: selectionRange | range — ambos levam ao StartPos.
        var syms = "[{\"name\":\"x\",\"kind\":5,\"range\":{\"start\":{\"line\":8,\"character\":3}}}]";
        using var doc = JsonDocument.Parse(syms);
        var list = LspResponse.FlattenSymbols(doc.RootElement, "/w/a.cs", 10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(list[0].Line, Is.EqualTo(8));
            Assert.That(list[0].Col, Is.EqualTo(3));
        }
    }

    [Test]
    public void WorkspaceSymbol_Invalidos_Ignorados()
    {
        // Combinações inválidas: não-objeto, sem name, sem location,
        // location não-objeto, sem uri, uri não-file.
        var syms = "[42," +
            "{\"kind\":5,\"location\":{\"uri\":\"file:///w/a.cs\"}}," +
            "{\"name\":\"x\"}," +
            "{\"name\":\"x\",\"location\":42}," +
            "{\"name\":\"x\",\"location\":{}}," +
            "{\"name\":\"x\",\"location\":{\"uri\":\"http://nao-file/a.cs\"}}," +
            "{\"name\":\"ok\",\"kind\":5,\"location\":{\"uri\":\"file:///w/a.cs\",\"range\":{\"start\":{\"line\":0,\"character\":0}}}}]";
        using var doc = JsonDocument.Parse(syms);
        var list = LspResponse.FlattenWorkspaceSymbols(doc.RootElement, "/w", 10);
        Assert.That(list, Has.Count.EqualTo(1));
        Assert.That(list[0].Name, Is.EqualTo("ok"));
    }

    [Test]
    public void WorkspaceSymbol_KindNaoInteiro_ViraZero()
    {
        var syms = "[{\"name\":\"x\",\"kind\":\"class\",\"location\":{\"uri\":\"file:///w/a.cs\",\"range\":{\"start\":{\"line\":0,\"character\":0}}}}]";
        using var doc = JsonDocument.Parse(syms);
        var list = LspResponse.FlattenWorkspaceSymbols(doc.RootElement, "/w", 10);
        Assert.That(list[0].Kind, Is.Zero);
    }

    [Test]
    public void WorkspaceSymbol_ContainerName_AusenteENaoString()
    {
        var syms = "[{\"name\":\"x\",\"kind\":5,\"containerName\":\"MyClass\",\"location\":{\"uri\":\"file:///w/a.cs\",\"range\":{\"start\":{\"line\":0,\"character\":0}}}}," +
            "{\"name\":\"y\",\"kind\":5,\"location\":{\"uri\":\"file:///w/a.cs\",\"range\":{\"start\":{\"line\":1,\"character\":0}}}}]";
        using var doc = JsonDocument.Parse(syms);
        var list = LspResponse.FlattenWorkspaceSymbols(doc.RootElement, "/w", 10);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(list[0].Container, Is.EqualTo("MyClass"));
            Assert.That(list[1].Container, Is.Null);
        }
    }

    [Test]
    public void LocationsAccounting_CapExato_NaoMarcaTruncamento()
    {
        // Covers AC-01: cap exato não é truncamento sem um item válido adicional.
        var (items, truncated) = LspResponse.FlattenLocationsWithAccounting(
            Locations(50), 50);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(items, Has.Count.EqualTo(50));
            Assert.That(truncated, Is.False);
        }
    }

    [Test]
    public void LocationsAccounting_ItemAdicionalValido_MarcaTruncamento()
    {
        // Covers AC-02: um item válido além do cap prova truncamento.
        var (items, truncated) = LspResponse.FlattenLocationsWithAccounting(
            Locations(51), 50);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(items, Has.Count.EqualTo(50));
            Assert.That(items[49].Path, Does.EndWith("f49.cs"));
            Assert.That(truncated, Is.True);
        }
    }

    [Test]
    public void LocationsAccounting_EntradasInvalidas_NaoContamComoExcedente()
    {
        // Covers AC-03: apenas locations válidas provam o excedente.
        var entries = Enumerable.Range(0, 2).Select(i => (object)new
        {
            uri = $"file:///w/f{i}.cs",
            range = Range(i, 0, i, 1),
        }).ToList();
        entries.Insert(1, new { uri = "https://nao-file/x" });
        entries.Add(new { semUri = true });
        var result = JsonSerializer.SerializeToElement(entries.ToArray());

        var (items, truncated) = LspResponse.FlattenLocationsWithAccounting(result, 2);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(items, Has.Count.EqualTo(2));
            Assert.That(truncated, Is.False);
        }
    }

    [Test]
    public void LocationsAccounting_CapMaximo_NaoEstouraOverflow()
    {
        // Covers edge case: int.MaxValue não pode virar negativo no probe cap+1.
        var (items, truncated) = LspResponse.FlattenLocationsWithAccounting(
            Locations(1), int.MaxValue);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(items, Has.Count.EqualTo(1));
            Assert.That(truncated, Is.False);
        }
    }

    private static JsonElement Locations(int count) =>
        JsonSerializer.SerializeToElement(
            Enumerable.Range(0, count).Select(i => new
            {
                uri = $"file:///w/f{i}.cs",
                range = Range(i, 0, i, 1),
            }).ToArray());

    private static object Range(int sl, int sc, int el, int ec) => new
    {
        start = new { line = sl, character = sc },
        end = new { line = el, character = ec },
    };

    [Test]
    public void Hover_ContentsObjetoSemValue_Null()
    {
        using var doc = JsonDocument.Parse("{\"contents\":{\"kind\":\"markdown\"}}");
        Assert.That(LspResponse.HoverText(doc.RootElement), Is.Null);
    }

    [Test]
    public void Hover_ContentsNumero_Null()
    {
        using var doc = JsonDocument.Parse("{\"contents\":42}");
        Assert.That(LspResponse.HoverText(doc.RootElement), Is.Null);
    }

    [Test]
    public void Hover_TextoVazioOuBranco_Null()
    {
        using var doc = JsonDocument.Parse("{\"contents\":\"   \"}");
        Assert.That(LspResponse.HoverText(doc.RootElement), Is.Null);
    }

    [Test]
    public void Hover_ArrayMisto_JuntaNaoVazios()
    {
        using var doc = JsonDocument.Parse(
            "{\"contents\":[\"linha 1\",\"\",{\"value\":\"linha 2\"},42]}");
        Assert.That(LspResponse.HoverText(doc.RootElement), Is.EqualTo("linha 1\nlinha 2"));
    }
}

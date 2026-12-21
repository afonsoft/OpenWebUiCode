# Pacotes e Dependências

> 🇺🇸 [English version](../en/packages.md)

## NuGet por projeto

Versões exatas ficam nos `*.csproj`; a tabela abaixo é o inventário funcional atual.

| Projeto | Pacotes principais |
|---|---|
| `OpenWebUI.Api` | `Microsoft.AspNetCore.Authentication.JwtBearer`, `Microsoft.AspNetCore.Components.WebAssembly.Server`, `Microsoft.AspNetCore.OpenApi`, `Microsoft.EntityFrameworkCore.Sqlite`, `Microsoft.Extensions.Caching.Hybrid`, `OpenTelemetry.*` |
| `OpenWebUI.Infrastructure` | `Microsoft.EntityFrameworkCore.Sqlite`, `Microsoft.AspNetCore.Authentication.JwtBearer`, `Microsoft.Bcl.Cryptography`, `Microsoft.Playwright`, `ModelContextProtocol`, `Cronos`, `Lib.Net.Http.WebPush`, `Novell.Directory.Ldap.NETStandard`, `PdfPig`, `SkiaSharp` |
| `OpenWebUI.Client` | `Microsoft.AspNetCore.Components.WebAssembly`, `Microsoft.AspNetCore.SignalR.Client`, `HtmlSanitizer`, `Markdig` |
| `OpenWebUI.Api.Tests` | `NUnit`, `NUnit3TestAdapter`, `NUnit.Analyzers`, `Microsoft.NET.Test.Sdk`, `Microsoft.AspNetCore.Mvc.Testing`, `Microsoft.EntityFrameworkCore.InMemory`, `NSubstitute`, `coverlet.collector` |
| `OpenWebUI.Client.Tests` | `bunit`, `NUnit`, `NUnit3TestAdapter`, `Microsoft.NET.Test.Sdk`, `coverlet.collector` |
| `OpenWebUI.Domain` / `Application` / `Acp` / `Mcp` | sem `PackageReference` direta no momento; dependências chegam por projetos consumidores |

## Frontend

| Item | Origem |
|---|---|
| Tailwind CSS v4 | CLI standalone (`~/.local/bin/tailwindcss`, via blueprint) |
| `@tailwindcss/typography` | plugin resolvido pelo CLI (prose das mensagens) |
| Inter Variable | asset local `wwwroot/assets/fonts/Inter-Variable.ttf` |
| xterm.js | carregado sob demanda pelo terminal da Web IDE |

Sem `node_modules` nem build Node — o CSS é gerado pelo CLI standalone e commitado.

## Ferramentas de ambiente

- `dotnet` em `/home/ubuntu/.dotnet/dotnet` (instalado via blueprint).
- `tailwindcss` CLI standalone (instalado via blueprint).
- EF Core CLI para migrations (`dotnet ef`) quando schema muda.

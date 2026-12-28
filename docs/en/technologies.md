# Technologies

> 🇧🇷 [Versão em português](../pt/technologies.md)

| Layer | Technology | Version |
|--------|-----------|--------|
| Runtime | .NET | 10.0 (SDK 10.0.401) |
| Language | C# | 14 |
| Frontend | Blazor WebAssembly | .NET 10 |
| Backend | ASP.NET Core Minimal APIs | .NET 10 |
| ORM | Entity Framework Core | 10.0 |
| Database | SQLite (`data/openwebui.db`; `webui.db` is legacy/baseline) | — |
| Auth | JWT Bearer + `sk-*` keys | — |
| CSS | Tailwind CSS | v4 (static output) |
| Font | Inter Variable | `wwwroot/assets/fonts/` |
| Tests | NUnit + NUnit3TestAdapter | — |
| Container | Docker multi-stage | `mcr.microsoft.com/dotnet/*:10.0` |
| CI | GitHub Actions | `ubuntu-latest` |

## Notes

- `MapStaticAssets()` is required to serve the WASM (fingerprint placeholders `#[.{fingerprint}]`).
- Tailwind CSS is generated outside the .NET build (`tailwind.input.css` → `wwwroot/css/tailwind.css`, committed).
- Theme: `.dark` on `<html>` + `localStorage webui.theme`, applied pre-paint.

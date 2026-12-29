# syntax=docker/dockerfile:1
# Open WebUI (.NET) — multi-stage build, padrão afonsoft/KnowledgeRAG.
# Stage 1: .NET SDK 10 → publish self-contained para linux-x64/arm64.
# Stage 2: runtime-deps (Debian slim) + git, curl, gh CLI, NVM (Node 22 LTS
# default + `nvm` wrapper p/ shells não-interativos), RTK+Caveman para
# otimização local de tokens, toolbelt enxuto do
# agente (rg/fd/jq/sqlite3/...), Chromium do Playwright (browser_navigate/
# act/observe + browser_screenshot), tesseract (OCR do visual loop),
# volume /data com DATA_ROOT=/data — uploads,
# workspaces do IDE, checkpoints e worktrees persistem no volume (o content
# root /app pertence a root e não é gravável pelo processo); healthcheck em
# /health.
#
# NOTA: linux-musl-x64/Alpine não é possível — o cliente Blazor WASM hospedado
# restaura Microsoft.NETCore.App.Runtime.Mono.<rid>, que não é publicado para
# musl. bookworm-slim é a menor base glibc que mantém shell para o HEALTHCHECK.

FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Restore primeiro (cache de camadas) — só os projetos que a Api referencia.
COPY OpenWebUI.slnx ./
COPY src/OpenWebUI.Domain/OpenWebUI.Domain.csproj             src/OpenWebUI.Domain/
COPY src/OpenWebUI.Application/OpenWebUI.Application.csproj   src/OpenWebUI.Application/
COPY src/OpenWebUI.Infrastructure/OpenWebUI.Infrastructure.csproj src/OpenWebUI.Infrastructure/
COPY src/OpenWebUI.Api/OpenWebUI.Api.csproj                   src/OpenWebUI.Api/
COPY src/OpenWebUI.Client/OpenWebUI.Client.csproj             src/OpenWebUI.Client/
# NOTA: sem -r aqui — um RID no `dotnet restore` se propaga ao client Blazor
# WASM, que passa a exigir um pacote Mono.<rid> inexistente. O RID fica no
# `publish`, cuja restore implícita o delimita corretamente.
# O cache mount do BuildKit preserva o cache NuGet entre builds — a CI
# publica cache type=gha, então os restores dentro da imagem não baixam de novo.
RUN --mount=type=cache,target=/root/.nuget/packages \
    dotnet restore src/OpenWebUI.Api/OpenWebUI.Api.csproj

# wasm-tools: sem ele o publish do client Blazor pula os passes de otimização
# (o SDK avisa "Publishing without optimizations"). O passo nativo roda emcc,
# que chama `python` — ausente na imagem sdk, então instala python3 e faz alias.
RUN dotnet workload install wasm-tools \
 && apt-get update \
 && apt-get install -y --no-install-recommends python3 \
 && ln -sf /usr/bin/python3 /usr/local/bin/python \
 && rm -rf /var/lib/apt/lists/*

COPY src/ src/
# O RID segue a arquitetura da própria imagem (nativa ou --platform/QEMU):
# `docker build` simples não injeta TARGETARCH, então uname é a fonte confiável.
RUN --mount=type=cache,target=/root/.nuget/packages \
    case "$(uname -m)" in \
      x86_64)  RID=linux-x64 ;; \
      aarch64) RID=linux-arm64 ;; \
      *) echo "Unsupported arch: $(uname -m)" >&2; exit 1 ;; \
    esac && \
    dotnet publish src/OpenWebUI.Api/OpenWebUI.Api.csproj \
      -c Release -r "$RID" --self-contained true -o /app/publish

# csharp-ls — language server de C# do LSP do agente
# (SPEC-20261009-lsp-diagnostics): instalado como dotnet tool no stage SDK;
# no runtime-deps roda sobre o runtime compartilhado de /opt/dotnet.
# Pin: o 0.29.0+ só tem assets net11.0 (incompatível com SDK .NET 10
# do stage de build — dotnet tool falha sem DotnetToolSettings.xml).
RUN dotnet tool install --tool-path /tools csharp-ls --version 0.28.0

# Caveman 5.1.0 ainda não publicou binários com Go 1.26.12/x.net 0.64.0;
# o release upstream usa Go 1.26.11/x.net 0.62.0 com CVEs HIGH no stdlib/net.
# Compilamos o commit exato do release com o toolchain corrigido, preservando
# os dois binários cgo/tree-sitter estáticos, em vez de degradar para pure-Go.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS caveman-build
ARG CAVEMAN_COMMIT=35c0b3066f039a5e49f07faec2585270da15e37f
ARG CAVEMAN_GO_VERSION=1.26.12
ARG CAVEMAN_GO_SHA256_AMD64=625e6b3f7170876645a980a9c5813c1bba8b3182ba2d06f002b8dcbb599b9f1f
ARG CAVEMAN_GO_SHA256_ARM64=f9d17b1a3568a74cf5ff519f43de64dd6b90460fb0fc875324b3df8aba991428
ARG CAVEMAN_ZIG_VERSION=0.16.0
ARG CAVEMAN_ZIG_SHA256_AMD64=70e49664a74374b48b51e6f3fdfbf437f6395d42509050588bd49abe52ba3d00
ARG CAVEMAN_ZIG_SHA256_ARM64=ea4b09bfb22ec6f6c6ceac57ab63efb6b46e17ab08d21f69f3a48b38e1534f17
WORKDIR /src/caveman
RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates curl git xz-utils \
 && rm -rf /var/lib/apt/lists/* \
 && arch="$(uname -m)" \
 && case "$arch" in \
      x86_64) go_arch=amd64; goarch=amd64; zig_arch=x86_64; zig_target=x86_64-linux-musl; \
        go_sha="$CAVEMAN_GO_SHA256_AMD64"; zig_sha="$CAVEMAN_ZIG_SHA256_AMD64" ;; \
      aarch64) go_arch=arm64; goarch=arm64; zig_arch=aarch64; zig_target=aarch64-linux-musl; \
        go_sha="$CAVEMAN_GO_SHA256_ARM64"; zig_sha="$CAVEMAN_ZIG_SHA256_ARM64" ;; \
      *) echo "Unsupported arch: $arch" >&2; exit 1 ;; \
    esac \
 && curl --proto '=https' --proto-redir '=https' -fsSL \
      "https://go.dev/dl/go${CAVEMAN_GO_VERSION}.linux-${go_arch}.tar.gz" -o /tmp/go.tar.gz \
 && echo "$go_sha  /tmp/go.tar.gz" | sha256sum -c - \
 && mkdir -p /opt/go \
 && tar -xzf /tmp/go.tar.gz -C /opt/go --strip-components=1 \
 && curl --proto '=https' --proto-redir '=https' -fsSL \
      "https://ziglang.org/download/${CAVEMAN_ZIG_VERSION}/zig-${zig_arch}-linux-${CAVEMAN_ZIG_VERSION}.tar.xz" \
      -o /tmp/zig.tar.xz \
 && echo "$zig_sha  /tmp/zig.tar.xz" | sha256sum -c - \
 && mkdir -p /opt/zig \
 && tar -xJf /tmp/zig.tar.xz -C /opt/zig --strip-components=1 \
 && rm /tmp/go.tar.gz /tmp/zig.tar.xz \
 && git init . \
 && git remote add origin https://github.com/JuliusBrussee/caveman.git \
 && git fetch --depth 1 origin "$CAVEMAN_COMMIT" \
 && git checkout --detach FETCH_HEAD \
 && /opt/go/bin/go mod edit -require=golang.org/x/net@v0.64.0 \
 && /opt/go/bin/go mod tidy \
 && mkdir -p /caveman-bin \
 && version="$(cat packages/cli/BINARY_RELEASE)" \
 && build_cgo() { \
      name="$1"; pkg="$2"; \
      env CGO_ENABLED=1 GOOS=linux GOARCH="$goarch" \
        CC="/opt/zig/zig cc -target ${zig_target}" \
        /opt/go/bin/go build -trimpath -tags netgo,osusergo \
          -ldflags "-X main.version=${version} -buildid= -w -linkmode external -extldflags '-static -s'" \
          -o "/caveman-bin/${name}" "$pkg"; \
    } \
 && build_pure() { \
      name="$1"; pkg="$2"; \
      env CGO_ENABLED=0 GOOS=linux GOARCH="$goarch" \
        /opt/go/bin/go build -trimpath \
          -ldflags "-X main.version=${version}" \
          -o "/caveman-bin/${name}" "$pkg"; \
    } \
 && build_cgo caveman-proxy ./proxy/cmd/caveman-proxy \
 && build_cgo caveman-engine ./engine/cmd/caveman-engine \
 && build_pure caveman-mcp ./mcp/cmd/caveman-mcp \
 && build_pure cavemem ./mem/cmd/cavemem \
 && build_pure caveman-browse ./browse/cmd/caveman-browse \
 && build_pure caveman-shrink ./shrink/cmd/caveman-shrink \
 && /caveman-bin/caveman-engine version --json | grep -q "$version" \
 && /opt/go/bin/go version -m /caveman-bin/caveman-engine | grep -q "go${CAVEMAN_GO_VERSION}" \
 && /opt/go/bin/go version -m /caveman-bin/caveman-engine | grep -q 'golang.org/x/net[[:space:]]*v0.64.0' \
 && ldd /caveman-bin/caveman-engine 2>&1 | grep -q 'not a dynamic executable' \
 && /caveman-bin/caveman-engine evals run >/dev/null

FROM mcr.microsoft.com/dotnet/runtime-deps:10.0 AS runtime

# curl para o HEALTHCHECK; git para o workspace IDE; sudo para o agente
# (shell_exec roda com permissão total dentro do container — single-tenant);
# tesseract-ocr para o OCR opcional do browser visual loop.
# GitHub CLI (binário multi-arch, mesmo layer — S7031): o agente usa
# `gh`/`git push` com o GITHUB_TOKEN/GIT_ASKPASS do AgentSecretsEnvService.
ARG GH_VERSION=2.108.0
RUN apt-get update \
 && apt-get upgrade -y \
 && apt-get install -y --no-install-recommends curl git sudo procps tesseract-ocr libatomic1 \
 && rm -rf /var/lib/apt/lists/* \
 && mkdir -p /data/workspaces \
 && arch="$(uname -m)" \
 && case "$arch" in x86_64) GH_ARCH=amd64 ;; aarch64) GH_ARCH=arm64 ;; \
      *) echo "Unsupported arch: $arch" >&2; exit 1 ;; esac \
 && curl -fsSL "https://github.com/cli/cli/releases/download/v${GH_VERSION}/gh_${GH_VERSION}_linux_${GH_ARCH}.tar.gz" \
    | tar -xz -C /usr/local/bin --strip-components=2 "gh_${GH_VERSION}_linux_${GH_ARCH}/bin/gh"

# Toolbelt enxuto do agente (~35MB): busca (ripgrep, fd-find → fd), dados
# (jq, file, tree, sqlite3 — lê a própria base do app), rede (dnsutils, ping,
# netcat, openssh-client p/ git+ssh), arquivos (unzip/zip/rsync), debug
# (lsof, strace, psmisc), shell (shellcheck) e terminal (tmux, nano, less,
# htop). Runtimes pesados (python, gcc) ficam de fora de propósito — o
# agente tem root+sudo e instala sob demanda.
# bubblewrap: binário presente para o sandbox opcional do shell_exec
# (SPEC-20261031-sandboxed-exec) — sem efeito enquanto Sandbox:Enabled=false;
# quando a flag for ativada o confinamento funciona sem rebuild da imagem.
RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      jq ripgrep fd-find unzip zip sqlite3 tree file nano lsof dnsutils \
      iputils-ping netcat-openbsd openssh-client rsync tmux htop shellcheck \
      less psmisc strace bubblewrap \
 && ln -sf /usr/bin/fdfind /usr/local/bin/fd \
 && rm -rf /var/lib/apt/lists/*

# NVM (gerenciador de Node multi-versão): NVM_DIR fixo em /opt/nvm, Node
# ${NODE_MAJOR} LTS como default. shell_exec/PTY usam shells não-interativos
# que não leem profile, então entregamos: (a) symlinks de node/npm/npx do
# default em /usr/local/bin (sempre no PATH); (b) wrapper /usr/local/bin/nvm
# que faz source do nvm.sh — `nvm install 20`, `nvm exec 20 node app.js`
# funcionam em qualquer shell; (c) profile.d + bash.bashrc p/ interativos.
ARG NVM_VERSION=0.40.8
ARG NODE_MAJOR=22
ARG NPM_VERSION=12.2.3
ENV NVM_DIR=/opt/nvm
RUN git clone --depth 1 -b "v${NVM_VERSION}" https://github.com/nvm-sh/nvm.git "$NVM_DIR" \
 && . "$NVM_DIR/nvm.sh" --no-use \
 && nvm install "$NODE_MAJOR" \
 && nvm alias default "$NODE_MAJOR" \
 && npm install -g "npm@${NPM_VERSION}" \
 && npm --version \
 && nvm cache clear \
 && NODE_BIN="$(dirname "$(nvm which default)")" \
 && ln -s "$NODE_BIN/node" /usr/local/bin/node \
 && ln -s "$NODE_BIN/npm" /usr/local/bin/npm \
 && ln -s "$NODE_BIN/npx" /usr/local/bin/npx \
 && printf '#!/bin/sh\n. /opt/nvm/nvm.sh --no-use\nnvm "$@"\n' > /usr/local/bin/nvm \
 && chmod +x /usr/local/bin/nvm \
 && printf 'export NVM_DIR=/opt/nvm\n[ -s "$NVM_DIR/nvm.sh" ] && . "$NVM_DIR/nvm.sh"\n' > /etc/profile.d/nvm.sh \
 && printf '. /etc/profile.d/nvm.sh\n' >> /etc/bash.bashrc

# Otimizadores locais de tokens (SPEC-20261210-token-optimization): RTK
# OSS/Apache para rewrite/compressão de comandos e Caveman para compressão
# recuperável de saídas grandes. Versões pinadas; o script valida checksum
# do RTK, a instalação npm pinada do Caveman e a presença dos binários.
# Os companions Go vêm do stage caveman-build corrigido; o download upstream
# fica desativado para não reintroduzir os binários vulneráveis assinados.
ARG RTK_VERSION=v1.3.0
ARG CAVEMAN_VERSION=5.1.0
COPY --from=caveman-build /caveman-bin/ /usr/local/bin/
COPY scripts/install-token-optimizers.sh /tmp/install-token-optimizers.sh
RUN chmod +x /tmp/install-token-optimizers.sh \
 && RTK_VERSION="$RTK_VERSION" CAVEMAN_VERSION="$CAVEMAN_VERSION" \
      RTK_EDITION=oss RTK_INSTALL_DIR=/usr/local/bin \
      CAVEMAN_SKIP_BINARY_DOWNLOAD=true \
      /tmp/install-token-optimizers.sh \
 && rm /tmp/install-token-optimizers.sh

# SDK .NET compartilhado (não só runtime): o csharp-ls do LSP do agente
# (SPEC-20261009-lsp-diagnostics) resolve o SDK via MSBuildLocator e falha
# no initialize sem ele ("No .NET SDKs were found"). O app segue
# self-contained; o SDK também põe `dotnet` no PATH p/ o agente
# (restore/build/test nos workspaces).
# ROLL_FORWARD=LatestMajor: tools compiladas p/ TFM anterior rodam sobre o
# runtime mais novo sem reinstalação. dotnet-user-jwts é um gerador interativo
# de tokens de desenvolvimento fora do fluxo do agente e carrega dependência
# vulnerável no SDK 10.0.405; remover reduz superfície sem afetar build/test.
ARG DOTNET_SDK_CHANNEL=10.0
ENV DOTNET_ROOT=/opt/dotnet \
    DOTNET_ROLL_FORWARD=LatestMajor
RUN curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/dotnet-install.sh \
 && bash /tmp/dotnet-install.sh --channel "$DOTNET_SDK_CHANNEL" \
      --install-dir /opt/dotnet \
 && rm /tmp/dotnet-install.sh \
 && rm -rf /opt/dotnet/sdk/*/DotnetTools/dotnet-user-jwts \
 && ln -s /opt/dotnet/dotnet /usr/local/bin/dotnet
COPY --from=build /tools /opt/tools
ENV PATH=/opt/tools:$PATH

WORKDIR /app
COPY --from=build /app/publish ./

# Chromium + libs de SO via driver do Playwright publicado em .playwright/
# (instala em /root/.cache/ms-playwright — mesmo path que BrowserSessionService
# e BrowserScreenshotService procuram; USER é root). --with-deps roda o
# apt-get das dependências do browser, então fica depois do COPY e antes do
# rm final das listas.
RUN case "$(uname -m)" in x86_64) N=linux-x64 ;; aarch64) N=linux-arm64 ;; \
      *) echo "Unsupported arch: $(uname -m)" >&2; exit 1 ;; esac \
 && /app/.playwright/node/$N/node /app/.playwright/package/cli.js install --with-deps chromium \
 && rm -rf /var/lib/apt/lists/*

# DATA_ROOT alimenta DataPaths.Root: tudo que o app grava em runtime
# (uploads, workspaces, checkpoints, worktrees) pousa no volume — sem
# isso o app tentaria criar /app/data e tomaria 500 (EACCES, /app é root).
ENV ASPNETCORE_URLS=http://+:8080 \
    DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    ConnectionStrings__Default="Data Source=/data/openwebui.db" \
    DATA_ROOT=/data \
    RTK_TELEMETRY_DISABLED=1 \
    RTK_DB_PATH=/data/rtk.db \
    RTK_RECALL_DB=/data/rtk-recall.db \
    CAVEMAN_TELEMETRY=0 \
    CAVEMAN_DB=/data/caveman.db \
    CAVEMAN_CCR_DB=/data/caveman-ccr.db

EXPOSE 8080
VOLUME ["/data"]
# root: o agente (shell_exec/jobs) precisa de permissão total no container —
# instalar ferramentas via apt, ler qualquer path, sudo sem senha.
# S6471 won't-fix (SPEC-20261031-sonar-vuln-code): decisão de design —
# deployment single-tenant onde o processo É o agente; trocar para user
# não-root quebraria shell_exec/apt/nvm e o /data volume.
USER root

# Probe /health — retorna 200 quando o processo está de pé.
HEALTHCHECK --interval=30s --timeout=5s --start-period=15s --retries=3 \
  CMD curl -fsS http://localhost:8080/health -o /dev/null || exit 1

ENTRYPOINT ["./OpenWebUI.Api"]

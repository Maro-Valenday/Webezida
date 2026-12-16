# syntax=docker/dockerfile:1
#
# Webezida - news content engine (ASP.NET Core Razor Pages + EF Core 8 / SQLite).
#
# DESIGN RULE: the engine talks to an LLM gateway over plain HTTP. It does NOT run a model, does
# NOT ship model weights and does NOT need a GPU. That is why there is no Python, no CUDA and no
# inference stage in this file, and why the `omniroute` CLI is NOT installed: point
# LlmGateway__BaseUrl at a gateway you already run and the container is complete.
#
# The container speaks plain HTTP on purpose. There is no TLS terminator inside and none is
# added: put nginx/Caddy/Traefik in front, terminate TLS there, and forward to the published port
# with X-Forwarded-Proto / X-Forwarded-Host. The app applies those headers itself
# (UseForwardedHeaders, first in the pipeline) but only from proxies you declare via
# Proxy__KnownProxies / Proxy__KnownNetworks.
#
# Build:  docker build -t webezida:latest .
# Run:    docker run --rm -p 8080:8080 \
#           -e Admin__Login=admin -e Admin__Password="$(openssl rand -hex 24)" \
#           -e LlmGateway__BaseUrl=https://llm-gateway.example.com/v1 \
#           -v webezida-data:/var/lib/webezida webezida:latest

ARG SDK_IMAGE=mcr.microsoft.com/dotnet/sdk:8.0
ARG RUNTIME_IMAGE=mcr.microsoft.com/dotnet/aspnet:8.0

# ---------------------------------------------------------------------------------------------
# Stage 1 - build
# ---------------------------------------------------------------------------------------------
FROM ${SDK_IMAGE} AS build

WORKDIR /src

# global.json is copied on its own so the SDK is pinned BEFORE restore, exactly as on a developer
# machine. Copying it together with the sources would restore against whatever SDK happens to be
# current and only fail later, in the publish step.
COPY global.json ./
COPY Webezida.csproj ./
RUN dotnet restore "Webezida.csproj"

COPY . .

# --no-restore reuses the layer above. Release + trimmed-off-hostile settings only; no trimming,
# because Razor Pages reflection needs the full assembly at runtime.
RUN dotnet publish "Webezida.csproj" \
        --configuration Release \
        --no-restore \
        --output /out

# ---------------------------------------------------------------------------------------------
# Stage 2 - runtime
# ---------------------------------------------------------------------------------------------
FROM ${RUNTIME_IMAGE} AS runtime

# The container port is fixed here; WHAT the app binds to is controlled by ASPNETCORE_URLS,
# which defaults to this value and can be overridden per container.
ARG APP_PORT=8080

# Every mutable byte lives in Storage__DataDirectory: the SQLite file, its -wal/-shm siblings, the
# *.bak schema snapshots written by DbInitializer.BackupAsync, and the DataProtection key ring.
# Mounting that one path is enough to keep content AND admin sessions across container replacements.
ENV ASPNETCORE_URLS=http://+:${APP_PORT} \
    ASPNETCORE_ENVIRONMENT=Production \
    DOTNET_gcServer=1 \
    Storage__DataDirectory=/var/lib/webezida

WORKDIR /app

# The .NET 8 runtime image already provides an unprivileged `app` account (uid/gid 1654). The
# process never runs as root: it cannot write outside /app and /var/lib/webezida.
RUN mkdir -p /var/lib/webezida && chown -R app:app /app /var/lib/webezida

COPY --from=build --chown=app:app /out ./

VOLUME ["/var/lib/webezida"]

EXPOSE ${APP_PORT}

USER app

# No healthcheck instruction on purpose: the aspnet runtime image ships neither curl nor wget.
# The endpoint is `GET /health` -> {"ok":true,...}. From a compose file, use a healthcheck of
# `test: ["CMD-SHELL", "exec 3<>/dev/tcp/127.0.0.1/${APP_PORT} ..."]` or an external probe.
ENTRYPOINT ["dotnet", "Webezida.dll"]

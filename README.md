## ❤️ Support Webezida

Enjoying Webezida? Support its development!

- 💜 [Support on Boosty](https://boosty.to/n1cklann_st)
- 💛 [Donate via DonationAlerts](https://www.donationalerts.com/r/n1cklann)
 
 # Webezida

Webezida is a self hosted news collection and editorial application for games, hardware and technology. It collects RSS, Atom and selected HTML sources, extracts source backed facts, deduplicates items, applies deterministic quality checks and exposes approved material through a public news site and JSON endpoints.

The checked in default is deterministic and fail closed. A local or remote OpenAI compatible gateway, optional research stage, image finder and Telegram delivery are explicit opt ins. No model, model weights or API credential is included in this repository.

## Features

- ASP.NET Core Razor Pages admin UI and controller based API.
- SQLite storage managed by Entity Framework Core. The schema is created and upgraded at startup and source definitions are seeded idempotently.
- Background collection with RSS/HTML extraction, URL/title/content deduplication, source attribution and a renewable SQLite collector lease.
- Deterministic draft composition and `ContentQualityGate` checks for title, lead, body, language, facts, attribution, narrator and originality.
- Cookie authenticated `/Admin` area with fail fast production credentials, persisted Data Protection keys and same origin checks for mutating admin requests.
- Public localized pages under `/news/{language}`, public JSON under `/api/news`, RSS at `/rss` and `/rss/{language}`, sitemap, robots and `/health` endpoints.
- Optional local agent or external OpenAI compatible gateway for newsroom generation, translation and research. The gateway is configured outside the application.
- Optional Telegram queue with test and automatic modes. Credentials are read from environment configuration and are never returned by status endpoints.
- Optional Wikimedia Commons image search with URL, size, content and licence validation.

## Architecture

```text
RSS / Atom / HTML sources
          |
          v
RssCollector -> ArticleExtractor -> NewsPipeline -> ContentQualityGate
          |                                  |
          +---------- EF Core / SQLite -----+--> public pages and API
                                             +--> optional Telegram queue
                                             +--> optional AI gateway
```

Important directories:

- `Program.cs` — dependency injection, middleware, startup validation and hosted services.
- `Controllers/` — admin, public API, local agent and Telegram endpoints.
- `Pages/` — Razor Pages for the admin and public news site.
- `Services/` — collection, extraction, quality, AI gateway, Telegram and storage services.
- `Models/`, `Data/` — EF Core entities and `AppDbContext`.
- `tools/` — source for the isolated regression utilities. Their `bin/` and `obj/` output is local build data.
- `wwwroot/` — CSS, JavaScript and framework assets. `wwwroot/images/` is runtime downloaded content and is intentionally not part of a source checkout.

## Requirements

- .NET SDK 8.0.401 (the required SDK is pinned in `global.json`).
- PowerShell, Bash or another shell capable of setting environment variables.
- SQLite is provided by the .NET package; no separate database server is required.
- Docker is optional for the compose workflow.
- An OpenAI compatible gateway is required only when the newsroom AI opt in is enabled.

## Local setup

```powershell
git clone https://github.com/Maro-Valenday/Webezida.git
cd Webezida
dotnet restore Webezida.csproj
```

For Docker Compose, create local configuration outside Git:

```powershell
Copy-Item .env.example .env
# Edit .env and set ADMIN_LOGIN and a long random ADMIN_PASSWORD.
```

Direct `dotnet run` does not load a `.env` file automatically. Set the process environment
explicitly (or use your shell's environment-file support) before starting the application:

```powershell
$env:Admin__Login = "local-admin"
$env:Admin__Password = "replace-with-a-long-random-secret"
```

For a development run, the application can generate a temporary password when `Admin__Password` is empty. For any non Development environment both admin values are required and startup stops before opening the database if they are missing. Never use a sample value for a reachable deployment.

Start the application:

```powershell
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project Webezida.csproj --urls http://127.0.0.1:5123
```

Open `http://127.0.0.1:5123/` for the public site or `/Admin` for the authenticated admin area. The exact public language routes are `/news/{language}` and `/news/{language}/{id}`.

## Database and runtime data

`Services/DbInitializer.cs` runs before the web pipeline and creates or upgrades the SQLite schema. `Services/SourceSeeder.cs` then synchronizes configured source definitions. The default local data directory is `data-dir`; set `Storage__DataDirectory` to move it. Docker maps the same role to `/var/lib/webezida` in the `webezida-data` volume.

The data directory contains the database, SQLite WAL/SHM files, backups and Data Protection keys. Downloaded news images are written separately to `wwwroot/images`; that directory is runtime content and is ignored by Git. The default Docker Compose volume does not persist those images across image replacement. Uncomment the optional `webezida-images` volume in `docker-compose.yml` when image persistence is required. Back up the data volume using your normal SQLite safe backup procedure before upgrades; do not copy it into the repository.

The collector lease is designed for one writer against one file backed SQLite database. Delivery is at least once. Do not scale replicas or place the SQLite file on a network filesystem without a separate deployment review.

## Configuration

`.env.example` lists the supported environment names for Docker Compose and for operators who load an environment file into their shell. The application reads the process environment and normal .NET configuration providers; it does not parse `.env` files itself. .NET maps double underscores to nested configuration keys, for example `Admin__Password` maps to `Admin:Password`.

Required for production:

- `ADMIN_LOGIN` and `ADMIN_PASSWORD` when using Docker Compose, or `Admin__Login` and `Admin__Password` directly.
- `ALLOWED_HOSTS` with the host names served by the instance. Keep a reverse proxy in front of the plain HTTP application and configure `PROXY_KNOWN_PROXIES` or `PROXY_KNOWN_NETWORKS` before trusting forwarded headers.

The deterministic pipeline is controlled by `DETERMINISTIC_ONLY`, `COLLECTOR_*` and `PIPELINE_*`. Keep `PIPELINE_AUTO_PUBLISH=false` for a dry run. The source list and defaults are in `appsettings.json`; secrets belong in environment variables or a secret manager, never in JSON committed to Git.

## Optional local AI gateway

Webezida is a client. It does not download or start a model and no GPU or model weights are required by the application. To use the newsroom AI path:

1. Start an OpenAI compatible gateway separately and choose its `/v1` base URL.
2. For a direct process run, set `NEWSROOM__LOCAL_AGENT_ENABLED=true` and configure `NEWSROOM__AGENT_BASE_URL` or `LlmGateway__BaseUrl`. In Docker Compose, set the corresponding flat interpolation variable `LLM_GATEWAY_BASE_URL` in `.env`.
3. Set the gateway credential only through the environment or secret manager.
4. Probe `/api/admin/agent/status` and `/api/admin/agent/test` from an authenticated admin session.

The default is disabled and deterministic. If the local agent is unavailable, cloud fallback is allowed only when `NEWSROOM__LOCAL_AGENT_FALLBACK=true`. A failed or unauthenticated provider leaves the item ungenerated; it is not silently published as a machine translation. Live provider, quota and model behavior is not measured by the source-only regression checks.

## Optional Telegram delivery

Set `TELEGRAM__ENABLED=true` and `TELEGRAM__MODE=test` to exercise the durable queue without sending automatic publications. For automatic delivery also provide the bot token, target chat ID and public base URL, then verify `/api/admin/telegram/status`, `/queue` and `/probe`. Telegram is a separate external side effect; an item being `Published` means it is stored and visible in Webezida, not that Telegram delivery succeeded.

## Docker

The supplied `Dockerfile` builds a non trimmed .NET 8 image and runs it as the unprivileged `app` user. The container serves plain HTTP; terminate TLS in a configured reverse proxy.

```powershell
Copy-Item .env.example .env
# Set ADMIN_LOGIN and ADMIN_PASSWORD in .env.
docker compose build
docker compose up -d
docker compose logs -f webezida
```

Docker was not available in the preparation environment, so the compose build remains unmeasured here. Do not expose the container directly to the Internet without a firewall and TLS terminating proxy.

## Validation

The following checks were run against this checkout:

```powershell
dotnet build Webezida.csproj -c Release --no-restore
dotnet build tools/EditorialRegression/EditorialRegression.csproj -c Release --no-restore
dotnet build tools/LanguageQualityRegression/LanguageQualityRegression.csproj -c Release --no-restore
dotnet run --project tools/EditorialRegression/EditorialRegression.csproj -c Release
dotnet run --project tools/LanguageQualityRegression/LanguageQualityRegression.csproj -c Release
```

The application build passed with zero warnings and errors. The isolated tools passed 88 and 40 assertions respectively. There is no conventional test SDK project, so `dotnet test` is not evidence of a test suite. Docker, live startup with a persistent database, live AI providers and live Telegram delivery were not measured during preparation.

## Safe publication boundaries

Commit source, configuration templates, documentation, Razor views, static CSS/JavaScript and deliberate brand assets only. Do not commit `.env`, databases, WAL/SHM files, backups, key rings, cookies, logs, dumps, temporary build directories, downloaded `wwwroot/images`, generated screenshots, model files or provider caches. `.gitignore` encodes these boundaries; review `git status` and `git ls-files` before every push.

## Known limitations

- External RSS/HTML availability, licensing and source markup can change independently of Webezida.
- AI, OpenCode, OmniRoute, local agent, Wikimedia and Telegram integrations are opt in and require their own credentials and operational checks.
- SQLite is single writer and the collector's delivery guarantee is at least once.
- The application currently speaks HTTP and relies on a correctly configured trusted reverse proxy for HTTPS.
- DNS rebinding and deployment specific network topology require an environment level security review.
- Historical local audit reports are evidence for previous runs, not a guarantee of current external provider availability.

## License

SPDX-License-Identifier: MIT

Webezida is released under the MIT License. The MIT grant applies to the
Webezida project copyright held by Maro-Valenday. It does not automatically
cover third-party components, vendored libraries, logos, images, fonts or
other materials whose rights belong to others; see
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md) for the third-party materials
identified in this checkout.

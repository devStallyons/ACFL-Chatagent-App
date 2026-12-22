# Runtime image of the agent: API host and admin CLI (E01 7.3, FR-OPS-002).
# Build context: repository root. Bases pinned by digest; tags kept for readability.
#   docker build -f docker/agent.Dockerfile --build-arg GIT_SHA=$(git rev-parse HEAD) -t colorfly-aiagent:local .
#   bash scripts/ci/check-image.sh colorfly-aiagent:local
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

# Packages first: this layer is built again only when a project or lock file changes.
COPY global.json nuget.config Directory.Build.props Directory.Packages.props .editorconfig ./
COPY src/Colorfly.Agent.Api/Colorfly.Agent.Api.csproj src/Colorfly.Agent.Api/packages.lock.json src/Colorfly.Agent.Api/
COPY src/Colorfly.Agent.Catalogue/Colorfly.Agent.Catalogue.csproj src/Colorfly.Agent.Catalogue/packages.lock.json src/Colorfly.Agent.Catalogue/
COPY src/Colorfly.Agent.Cli/Colorfly.Agent.Cli.csproj src/Colorfly.Agent.Cli/packages.lock.json src/Colorfly.Agent.Cli/
COPY src/Colorfly.Agent.Core/Colorfly.Agent.Core.csproj src/Colorfly.Agent.Core/packages.lock.json src/Colorfly.Agent.Core/
COPY src/Colorfly.Agent.Eval/Colorfly.Agent.Eval.csproj src/Colorfly.Agent.Eval/packages.lock.json src/Colorfly.Agent.Eval/
COPY src/Colorfly.Agent.Infrastructure/Colorfly.Agent.Infrastructure.csproj src/Colorfly.Agent.Infrastructure/packages.lock.json src/Colorfly.Agent.Infrastructure/
COPY src/Colorfly.Agent.Migrations/Colorfly.Agent.Migrations.csproj src/Colorfly.Agent.Migrations/packages.lock.json src/Colorfly.Agent.Migrations/
COPY src/Colorfly.Agent.SqlGuard/Colorfly.Agent.SqlGuard.csproj src/Colorfly.Agent.SqlGuard/packages.lock.json src/Colorfly.Agent.SqlGuard/
RUN dotnet restore src/Colorfly.Agent.Api/Colorfly.Agent.Api.csproj --locked-mode \
 && dotnet restore src/Colorfly.Agent.Cli/Colorfly.Agent.Cli.csproj --locked-mode

# Embedded in the assemblies: contracts/VERSION, schemas/catalogue and the SQL scripts of the migrations.
COPY contracts/VERSION contracts/
COPY schemas/ schemas/
COPY src/ src/

# GIT_SHA is the commit that /version shows, not a secret. Messages of the packages in English only, and no native
# libraries of other operating systems. The Playwright driver (.playwright/) comes for the platform of the build only.
ARG GIT_SHA=
RUN for project in Api Cli; do \
      dotnet publish "src/Colorfly.Agent.$project/Colorfly.Agent.$project.csproj" -c Release --no-restore -o "/out/$project" \
        -p:ContinuousIntegrationBuild=true -p:SourceRevisionId="$GIT_SHA" -p:SatelliteResourceLanguages=en || exit 1; \
    done \
 && find /out -path '*/runtimes/*' -prune ! -name 'linux*' ! -name unix -exec rm -r {} +

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7

# Fonts for Hindi, English and the rupee sign in exports: Noto Sans and Noto Sans Devanagari, which Chromium embeds in pdf
# files (BR-EXP-E09-23). libatomic1: the Node.js of the Playwright driver below needs it to start.
RUN apt-get update \
 && apt-get install -y --no-install-recommends fonts-noto-core libatomic1 \
 && rm -rf /var/lib/apt/lists/*

# Headless Chromium for pdf files and chart pictures (E09, DR-0083), with its libraries, by the driver of the published
# Microsoft.Playwright package, so that browser and package always match. Only the headless shell; readable by app.
# The service starts it without a sandbox (no capabilities in compose) and with every request of a page aborted.
ENV PLAYWRIGHT_BROWSERS_PATH=/ms-playwright
COPY --from=build /out/Api/.playwright /app/.playwright/
RUN /app/.playwright/node/linux-*/node /app/.playwright/package/cli.js install --with-deps --only-shell chromium \
 && chmod -R a+rX /ms-playwright \
 && rm -rf /var/lib/apt/lists/* /tmp/*

# Folders for the volumes: tenant registry, Data Protection keys, exported files.
RUN install -d -m 0700 -o app -g app /var/lib/colorfly \
      /var/lib/colorfly/registry /var/lib/colorfly/keys /var/lib/colorfly/files \
 && ln -s /app/cli/colorfly-admin /usr/local/bin/colorfly-admin

WORKDIR /app
COPY --from=build /out/Api ./
COPY --from=build /out/Cli ./cli/

# What the service and the CLI read from Colorfly:DataRoot, /app/data by default. eval/ stays in the repository (E01 7.5).
COPY catalogue/ data/catalogue/
COPY guard/ data/guard/
COPY prompts/ data/prompts/
COPY tools/ data/tools/
COPY contracts/ data/contracts/
COPY config/ data/config/
COPY templates/ data/templates/

# 8080 public API, 8081 admin API (Colorfly:Listeners).
EXPOSE 8080 8081
USER $APP_UID
ENTRYPOINT ["dotnet", "/app/Colorfly.Agent.Api.dll"]

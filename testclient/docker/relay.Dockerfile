# Relay of the web test chat client, dev and staging only (E03 5.11, BR-OPS-E01-20).
# Build context: repository root. Bases pinned by digest; tags kept for readability.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
COPY global.json nuget.config Directory.Build.props Directory.Packages.props .editorconfig ./
COPY testclient/relay/Colorfly.TestClient.Relay.csproj testclient/relay/packages.lock.json testclient/relay/
RUN dotnet restore testclient/relay/Colorfly.TestClient.Relay.csproj --locked-mode
COPY testclient/relay/ testclient/relay/
RUN dotnet publish testclient/relay/Colorfly.TestClient.Relay.csproj -c Release --no-restore -o /out

FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7
WORKDIR /app
COPY --from=build /out ./
# No diagnostics socket: the container runs with a read-only file system.
ENV ASPNETCORE_HTTP_PORTS=8080 DOTNET_EnableDiagnostics=0
EXPOSE 8080
USER $APP_UID
ENTRYPOINT ["dotnet", "Colorfly.TestClient.Relay.dll"]

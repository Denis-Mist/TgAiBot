# syntax=docker/dockerfile:1

# ---- build: restore + compile (layer-cached by project files) ----
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
ENV DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
COPY Directory.Build.props Directory.Packages.props TgAiBot.sln ./
COPY src/TgAiBot.Core/TgAiBot.Core.csproj src/TgAiBot.Core/
COPY src/TgAiBot.Host/TgAiBot.Host.csproj src/TgAiBot.Host/
COPY tests/TgAiBot.Tests/TgAiBot.Tests.csproj tests/TgAiBot.Tests/
RUN dotnet restore TgAiBot.sln
COPY . .

# ---- optional: run the tests with `docker build --target test .` ----
FROM build AS test
RUN dotnet test TgAiBot.sln -c Release --no-restore

# ---- publish the bot ----
FROM build AS publish
RUN dotnet publish src/TgAiBot.Host/TgAiBot.Host.csproj -c Release --no-restore -o /app/publish

# ---- runtime: ASP.NET image (ICU included -> Russian text/culture work), non-root ----
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS final
RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /data \
    && chown app:app /data
WORKDIR /app
COPY --from=publish --chown=app:app /app/publish .

ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    DOTNET_EnableDiagnostics=0 \
    LANG=C.UTF-8 \
    ASPNETCORE_ENVIRONMENT=Production \
    # appsettings.json sets "Urls" to localhost; the unprefixed variable overrides it so that /health is reachable in Docker
    Urls=http://0.0.0.0:5088 \
    ASPNETCORE_URLS=http://0.0.0.0:5088 \
    # documents, knowledge.db, bot.db and logs all live in the /data volume
    DATA_DIR=/data

USER app
VOLUME ["/data"]
EXPOSE 5088
HEALTHCHECK --interval=30s --timeout=5s --start-period=40s --retries=3 \
    CMD curl -fsS http://127.0.0.1:5088/health | grep -q '"status":"ok"' || exit 1
ENTRYPOINT ["dotnet", "TgAiBot.Host.dll"]

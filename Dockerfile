# ---------- build stage ----------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# Copy csproj alone first so the restore layer is cached across code changes.
COPY src/rainuo-mcp-server/RainuoMcp.csproj src/rainuo-mcp-server/
RUN dotnet restore src/rainuo-mcp-server/RainuoMcp.csproj

COPY src/ src/

# No --no-restore here: COPY src/ overwrites the obj/ folder produced by the
# earlier restore, so publish must re-run an (incremental, cached) restore.
RUN dotnet publish src/rainuo-mcp-server/RainuoMcp.csproj \
        -c Release \
        -o /app/publish \
        /p:UseAppHost=false

# ---------- runtime stage ----------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# Chinese table/column names need ICU, so InvariantGlobalization must stay false.
ENV LANG=C.UTF-8 \
    LC_ALL=C.UTF-8 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    ASPNETCORE_HTTP_PORTS=8080 \
    RAINUO_TRANSPORT=http \
    RAINUO_URL=http://0.0.0.0:8080

# Run as non-root: last line of defence against container escape.
# curl is installed solely for the HEALTHCHECK below — /dev/tcp is a bash-only
# feature and the aspnet image ships dash as /bin/sh, so it cannot be used.
RUN apt-get update \
 && apt-get install -y --no-install-recommends curl \
 && rm -rf /var/lib/apt/lists/* \
 && groupadd --gid 1001 rainuo \
 && useradd --uid 1001 --gid rainuo --create-home --shell /usr/sbin/nologin rainuo \
 && mkdir -p /app/logs /app/cache /app/tmp /etc/rainuo \
 && chown -R rainuo:rainuo /app /etc/rainuo

COPY --from=build --chown=rainuo:rainuo /app/publish/ /app/

USER rainuo

EXPOSE 8080

# Probe must verify the HTTP service actually answers, not merely that a
# process exists.
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD curl -fsS -o /dev/null http://127.0.0.1:8080/health || exit 1

ENTRYPOINT ["dotnet", "rainuo_mcp.dll"]

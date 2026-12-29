# syntax=docker/dockerfile:1.7

# ---------- 构建阶段 ----------
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src

# 先单独复制 csproj 以利用层缓存：依赖不变时不重复 restore
COPY src/rainuo-mcp-server/RainuoMcp.csproj src/rainuo-mcp-server/
RUN dotnet restore src/rainuo-mcp-server/RainuoMcp.csproj

COPY src/ src/
RUN dotnet publish src/rainuo-mcp-server/RainuoMcp.csproj \
        -c Release \
        -o /app/publish \
        --no-restore \
        /p:UseAppHost=false

# ---------- 运行阶段 ----------
FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app

# 中文列名/表名需要 ICU，不能设 InvariantGlobalization=true
ENV LANG=C.UTF-8 \
    LC_ALL=C.UTF-8 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    ASPNETCORE_HTTP_PORTS=8080 \
    RAINUO_TRANSPORT=http \
    RAINUO_URL=http://0.0.0.0:8080

# 非 root 运行：容器逃逸时的最后一道防线
RUN groupadd --gid 1001 rainuo \
 && useradd --uid 1001 --gid rainuo --create-home --shell /usr/sbin/nologin rainuo \
 && mkdir -p /app/logs /app/cache /app/tmp /etc/rainuo \
 && chown -R rainuo:rainuo /app /etc/rainuo

COPY --from=build --chown=rainuo:rainuo /app/publish/ /app/

USER rainuo

EXPOSE 8080

# 探针必须在进程级验证 HTTP 服务真的能响应，而不是只看进程还在。
# 用 bash 的 /dev/tcp 做端口连通性 + 轻量 HTTP 请求，避免额外装 curl。
HEALTHCHECK --interval=30s --timeout=5s --start-period=20s --retries=3 \
    CMD ["/bin/sh", "-c", "exec 3<>/dev/tcp/127.0.0.1/8080 && printf 'GET /health HTTP/1.1\\r\\nHost: localhost\\r\\nConnection: close\\r\\n\\r\\n' >&3 && head -c 12 <&3 | grep -q 'HTTP/1.1 200'"]

ENTRYPOINT ["dotnet", "rainuo_mcp.dll"]

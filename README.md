# rainuo-mcp

雨诺 ERP（SQL Server）只读 MCP 服务。面向 AI Agent 的数据分析接入层，支持 HTTP streamable 传输与多租户隔离。

基于 [sqlserver-mcp](https://github.com/EdmondLu/sqlserver-mcp) 改造（MIT），
融合了 [sqlserver-mcp-server](https://github.com/GuerthCastro/sqlserver-mcp-server) 的
HTTP/Bearer 架构与 [db-semantic-mcp](https://github.com/chncaesar/db-semantic-mcp) 的
抽样脱敏策略，并新增雨诺专属的语义 lint。

## 为什么需要它

用通用 SQL Server MCP 查雨诺库，模型会**必然写错**。这个库有 2,119 张表、61,343 个字段，
无中文注释、无外键、71% 是空表，而且有一批只有实测才能发现的陷阱：

| 陷阱 | 后果 |
|---|---|
| `POSSellOutDetail.MaterielGuid` 存的是**商品编码**，不是 GUID | 用 `MATERIELGUID` 关联 = 静默返回 0 行 |
| `POSSellOut.CustomerGuid` 与任何客户表 0 匹配 | 客户维度分析根本做不了 |
| `SUBPHK` 与 `SUBFHD` **不是主从表**（`DH` 格式都不同） | 互相 JOIN = 0 行 |
| `POSSellOut.Amount` 对 71.7% 的 OMS 单恒为 0 | 用它统计销售额少算 5 倍 |
| `AmountTax < 0` 的 **91.7% 是 VIP 优惠券**，不是退货 | 退货率算成 52%（真实 3.9%） |
| `POSSellOut.WarehouseGuid` 全表只有一个值 `'1'` | 仓库维度分组无意义 |

`inspect_sql` 把这些变成工具级拦截，让模型在**执行前**就改掉。

## 架构

```
Hermes Agent / Claude / Cursor
        │  streamable-http + Bearer JWT
        ▼
┌──────────────────────────────────────┐
│  rainuo-mcp  (stateless)             │
│  ├─ HTTP 层：JWT 校验 → 租户凭据      │
│  ├─ 工具层：25 个（白名单裁剪）        │
│  ├─ 语义层：inspect_sql / 业务口径     │
│  └─ 执行层：只读校验 + 限额           │
└──────────────────────────────────────┘
        │  SQL Server (TDS)
        ▼
   雨诺 MYT / MYTTEST
```

## 快速开始

### Docker（推荐，Linux 部署）

```bash
cp .env.example .env
# 编辑 .env：填 RAINUO_API_TOKEN / RAINUO_DB_* 等
docker compose up -d

curl http://127.0.0.1:8091/health    # {"status":"ok",...}
curl http://127.0.0.1:8091/readyz    # {"status":"ready","mode":"static","user":"AI_read",...}
```

镜像基于 `mcr.microsoft.com/dotnet/aspnet:10.0`，**373 MB**，非 root（uid 1001）运行，
内置 `curl` 仅用于 HEALTHCHECK。实测 `Up (healthy)`。

> **国内网络注意**：Docker Hub 的 `dockerfile:1.7` 前端镜像拉不到，会给构建加上
> `# syntax=docker/dockerfile:1.7` 那行。本项目已移除该指令，只用 BuildKit 内置语法，
> 因此只需能访问 `mcr.microsoft.com` 即可构建。

常用运维命令：

```bash
docker compose logs -f             # 看日志（Serilog 同时写文件与 stdout）
docker compose restart             # 改 .env 后重启
docker compose down                # 停止
docker compose build --no-cache    # 强制重建
docker inspect rainuo-mcp --format '{{json .State.Health}}'   # 看探针详情
```

改配置不用重建镜像：`config/rainuo_mcp.json` 是以只读卷挂载的，
`docker compose restart` 即可生效。

### 本地开发

```bash
dotnet build src/rainuo-mcp-server/RainuoMcp.csproj -c Release

export RAINUO_DB_SERVER='47.120.45.111,1433'
export RAINUO_DB_USER='AI_read'
export RAINUO_DB_PASSWORD='<密码>'
export RAINUO_DB_ALLOWED_DATABASES='MYT,MYTTEST'
export RAINUO_API_TOKEN='test-token'
export RAINUO_AUTH_MODE='static'
export RAINUO_URL='http://127.0.0.1:8091'

dotnet src/rainuo-mcp-server/bin/Release/net10.0/rainuo_mcp.dll \
  --transport http --auth static --config config/rainuo_mcp.json
```

stdio 模式（本地单账号，适合开发调试）：

```bash
dotnet src/rainuo-mcp-server/bin/Release/net10.0/rainuo_mcp.dll --transport stdio
```

---

## Docker 部署完整指南

### 1. 前置条件

| 项 | 要求 |
|---|---|
| Docker | 24+（实测 29.10.2） |
| Docker Compose | v2（实测 v5.8.1） |
| 网络 | 能访问 `mcr.microsoft.com`（约 500MB 拉取量） |
| 数据库 | SQL Server 2016+，账号需 `db_datareader` |

若 Docker Hub 不可达（国内常见），本项目**不受影响** —— Dockerfile 不含
`# syntax=` 前端指令，只用 BuildKit 内置语法，基础镜像全部来自微软官方 registry。

### 2. 三步启动

```bash
# ① 复制配置模板
cp .env.example .env

# ② 生成强 token 并填入 .env
openssl rand -hex 32          # 或用任意 32 字节随机串
vi .env                       # 填 RAINUO_API_TOKEN / RAINUO_DB_*

# ③ 构建并启动
docker compose up -d
```

`.env` 最少需要这 5 项：

```bash
RAINUO_API_TOKEN=<32字节随机串>
RAINUO_DB_SERVER=47.120.45.111,1433
RAINUO_DB_USER=AI_read
RAINUO_DB_PASSWORD=<密码>
RAINUO_DB_ALLOWED_DATABASES=MYT,MYTTEST
```

### 3. 验证部署

```bash
# 健康检查（不鉴权，供探针用）
curl -s http://127.0.0.1:8091/health
# {"status":"ok","service":"rainuo-mcp","transport":"http","stateless":true,"authMode":"static",...}

# 就绪检查（验证凭据解析成功）
curl -s http://127.0.0.1:8091/readyz
# {"status":"ready","mode":"static","user":"AI_read","databases":["MYT","MYTTEST"]}

# 鉴权是否生效（应返回 401）
curl -s -o /dev/null -w '%{http_code}\n' -X POST http://127.0.0.1:8091/mcp
# 401

# 全套端到端验收（17 项）
python scripts/e2e.py
```

容器状态应为 `Up (healthy)`：

```bash
docker compose ps
# NAME         STATUS
# rainuo-mcp   Up 2 minutes (healthy)
```

### 4. 接入 MCP 客户端

**Hermes Agent**（streamable-http + JWT）：

```toml
# HERMES_HOME/config.toml
[[mcp.servers]]
name = "rainuo"
transport = "streamable-http"
url = "http://127.0.0.1:8091/mcp"
# JWT 模式由 Hermes 的凭据路由器注入 Authorization，无需在此写 token
```

**Claude Desktop / Cursor**（HTTP）：

```json
{
  "mcpServers": {
    "rainuo": {
      "type": "http",
      "url": "http://127.0.0.1:8091/mcp",
      "headers": { "Authorization": "Bearer <你的 RAINUO_API_TOKEN>" }
    }
  }
}
```

### 5. 运维操作

| 场景 | 命令 |
|---|---|
| 看实时日志 | `docker compose logs -f` |
| 看探针详情 | `docker inspect rainuo-mcp --format '{{json .State.Health}}'` |
| 改配置后生效 | `docker compose restart`（无需重建） |
| 改代码后重建 | `docker compose up -d --build` |
| 强制全量重建 | `docker compose build --no-cache` |
| 查看镜像大小 | `docker images rainuo-mcp` |
| 进容器排查 | `docker exec -it rainuo-mcp sh` |
| 停止 | `docker compose down` |
| 停止并删数据卷 | `docker compose down -v` |

### 6. 配置与持久化

**改配置不重建镜像**：`config/rainuo_mcp.json` 以只读卷挂载到
`/etc/rainuo/rainuo_mcp.json`，改完 `docker compose restart` 即可。

```bash
vi config/rainuo_mcp.json
docker compose restart
docker compose logs --tail 20     # 确认新配置已加载
```

**日志落盘位置（重要）**：服务把 `logs/` 相对**配置文件所在目录**解析，
配置文件在 `/etc/rainuo/`，因此日志实际写到：

```
/etc/rainuo/logs/rainuo_mcp-YYYYMMDD.log
```

`docker-compose.yml` 已把命名卷挂到 `/etc/rainuo/logs`，所以容器重建后日志不丢：

```bash
docker volume ls | grep rainuo          # 查看日志卷
docker run --rm -v rainuo-mcp_rainuo-logs:/l alpine ls /l   # 直接看卷内容
```

> 若改用 `--config /其他路径/x.json` 启动，日志目录会跟着变到
> `/其他路径/logs`，届时需同步调整卷挂载点。

### 7. Linux 生产部署注意事项

**端口绑定**：默认只绑 `127.0.0.1:8091`，不暴露公网。如需跨机访问，
应放在 nginx 反代之后，不要把 `8091` 直接开到公网：

```nginx
location /mcp {
    proxy_pass http://127.0.0.1:8091/mcp;
    proxy_http_version 1.1;
    proxy_set_header Host $host;
    proxy_set_header Authorization $http_authorization;
    proxy_buffering off;          # SSE 必须关闭缓冲
    proxy_read_timeout 600s;      # 大查询可能跑几分钟
}
```

**切换到 JWT 多租户**（生产必须）：

```bash
# .env
RAINUO_AUTH_MODE=jwt
RAINUO_JWT_ISSUER=https://sso.example.com/realms/ebmedical
RAINUO_JWT_AUDIENCE=rainuo-mcp
# 每个数据库账号的密码，按用户名大写命名
RAINUO_DB_PASSWORD_AI_READ=<密码>
```

**数据库连接**：容器需能访问 SQL Server 的 1433 端口。若数据库在内网，
确认 Docker 网桥能路由到该网段（`--network host` 可绕过但会失去端口隔离）。

**资源限制**：compose 已限制 `memory: 1G / cpus: 2.0`。本服务是 IO 密集型，
内存主要给连接池与结果集缓冲，1G 足够。

### 8. 常见问题

| 症状 | 原因 | 处理 |
|---|---|---|
| `Up (unhealthy)` | `/health` 不通 | `docker compose logs` 看启动错误 |
| `/readyz` 返回 503 | 凭据解析失败 | 检查 `RAINUO_DB_USER/PASSWORD` 是否设置 |
| `/mcp` 返回 401 | token 不匹配 | 确认 `.env` 的 `RAINUO_API_TOKEN` 与客户端一致 |
| `SQL_TIMEOUT` | 默认超时不足 | `config/rainuo_mcp.json` 里 `commandTimeoutSeconds` 提到 180+ |
| `SQL_LOCK_TIMEOUT` | 锁等待过短 | `lockTimeoutMs` 提到 30000 |
| 构建卡在 `docker/dockerfile` | 残留 `# syntax=` 行 | 删除该行，见第 1 节 |
| 日志文件找不到 | 路径随配置文件走 | 见第 6 节 |

---

## 鉴权与多租户

一条 MCP 连接会存活数小时、跨几十个会话和用户。**凭据必须绑请求，不能绑连接**，
否则 B 会拿到 A 的数据且不报错。

服务用 `AsyncLocal` 实现请求级凭据作用域：

```
请求 → Authorization: Bearer <JWT>
     → 验签 + exp/iss/aud 校验
     → 解析 db_user / tenant_id / roles claims
     → RuntimeTenantScope.Use(credential)   ← AsyncLocal，并发请求互不可见
     → 连接串按 (租户, 账号, 库) 三元组缓存   ← 不同租户永不共享
```

三种模式：

| 模式 | 用途 | 凭据来源 |
|---|---|---|
| `none` | 本机调试 | 环境变量 |
| `static` | 单租户内网 | 预共享 token + 环境变量账号 |
| `jwt` | 生产多租户 | Keycloak/OIDC 签发的 JWT |

JWT 模式下 token 只需携带账号**引用**，密码由服务端解析：

```json
{
  "iss": "https://sso.example.com/realms/ebmedical",
  "aud": "rainuo-mcp",
  "sub": "user-123",
  "tenant_id": "tenant-a",
  "db_user": "AI_read",
  "db_allowed_databases": ["MYT"],
  "realm_access": { "roles": ["rainuo-mcp-reader"] }
}
```

服务端按 `RAINUO_DB_PASSWORD_AI_READ` 环境变量取密码。生产建议换成
Vault/KMS：实现 `SecretResolver` 接口即可。

**明文密码绝不进 JWT**，也绝不落盘。

## 工具集

58 → 26 个（`ToolWhitelist` 在 `tools/list` 与 `tools/call` 双层过滤）。

**第一梯队（日常必用）**

| 工具 | 作用 |
|---|---|
| `search_schema` | **业务词 → 表**：说「销售额」「退货」直接定位到表/列 |
| `inspect_sql` | **语义 lint**：执行前拦截 9 类已实测陷阱 |
| `run_readonly_query` | 执行只读查询 |
| `describe_table` | 表结构（字段/类型/PK/索引/注释） |
| `find_objects` / `resolve_object` | 按名找表 |
| `find_column` | 反查字段（一次搜 61,343 列） |
| `sample_data` | 抽样看真实值（列级脱敏） |
| `get_business_rules` | 统计口径（sales/return/product/store/channel） |

**第二梯队（探索排错）**：`get_pitfalls`、`get_object_overview`、`profile_column`、
`get_indexes`、`get_constraints`、`get_foreign_keys`、`batch_metadata`、`describe_rainuo_env`

**第三梯队（大查询）**：`run_readonly_batch`、`explain_query_plan_summary`、
`validate_tsql_script`、`inspect_sql_paged`、`read_lob`、`describe_query_result`、
`test_connection`、`health_check`、`reload_connection`

### inspect_sql 示例

输入：

```sql
SELECT COUNT(*) FROM POSSellOutDetail d
JOIN ORGANIZATIONMATERIELINFO m ON m.MATERIELGUID = d.MaterielGuid
```

输出：

```json
{
  "ok": false,
  "findings": [{
    "severity": "error",
    "code": "BROKEN_JOIN",
    "message": "POSSellOutDetail.MaterielGuid 存的是商品编码（MATERIELCODE），不是 GUID。用 MATERIELGUID 关联必定返回 0 行。",
    "suggestion": "改为 m.MATERIELCODE = d.MaterielGuid",
    "evidence": "实测 14,247 个去重值：匹配 MATERIELCODE 14,244 (99.98%)，匹配 MATERIELGUID 0 (0%)"
  }]
}
```

检测项：

| code | 级别 | 含义 |
|---|---|---|
| `BROKEN_JOIN` | error | 必定返回 0 行的关联写法 |
| `SYNTAX` | error | T-SQL 语法错误（含行号/列号） |
| `METRIC_TRAP` | warning | 会静默算错的字段 |
| `NEGATIVE_AMOUNT_AS_RETURN` | warning | 用负数判定退货 |
| `EMPTY_TABLE` | warning | 引用 0 行的表 |
| `FULL_SCAN_RISK` | warning | 大表缺 WHERE/TOP |
| `UNSTABLE_PAGING` | warning | OFFSET 分页无 ORDER BY |
| `SALES_CALIBER_UNSPECIFIED` | info | 未说明销售额口径 |
| `SELECT_STAR` | info | 浪费上下文 |

### search_schema 示例

用户问「上个月销售额多少」，模型不知道该查哪张表：

```jsonc
// 请求
{ "keyword": "销售额" }

// 响应（节选）
{
  "keyword": "销售额",
  "results": [{
    "term": "销售额",
    "source": "verified",
    "evidence": "POS 销售必须用明细表 AmountTax。主表 Amount 对 71.7% 的 OMS 单恒为 0。",
    "targets": [
      { "table": "POSSellOutDetail", "column": "AmountTax", "weight": 100,
        "exists": true, "rowCount": 26957236, "columnCount": 52 }
    ]
  }],
  "suggestedTables": ["POSSellOutDetail", "ONLINE_ORDERDETAIL"]
}
```

**设计取舍**：`db-semantic-mcp` 用 LLM + 向量搜索，需 LLM key、一次 API 往返、
结果不稳定。雨诺是固定业务域，改用 26 条静态语义词典 + 真实元数据校验：

- 零 LLM 依赖，毫秒级响应（实测 4~1100ms，首次含连接开销）
- 结果可预测，带 `source` 标注（`verified` = 已实测 / `inferred` = 命名推断）
- 表不存在或 `rowCount = 0` 时返回 `warning`，不给误导性的空结果
- 每条映射都带 `evidence` 说明「为什么是这个表」，可审计

## 安全设计

| 层 | 措施 |
|---|---|
| 1 | SQL Server 账号仅 `db_datareader`，物理上写不了 |
| 2 | `ScriptDom` 语法树校验：单语句 + 必须 SELECT/WITH + 关键字黑名单 |
| 3 | `CommandTimeout` 上限 + 行数/字节限额 + 单元格截断 |
| 4 | `sample_data` 列级脱敏：`*phone*` `*id_card*` `*password*` → `[REDACTED]` |

**不实现 `readwrite` 模式**：`AI_read` 无写权限，做了也无法验证，属于虚假能力。

## 配置

`config/rainuo_mcp.json`（数据库与限额）与 `.env`（部署与凭据）分离：

- 配置文件管业务域：服务器、允许的库、限额、安全开关、脱敏规则
- 环境变量管部署形态：监听地址、鉴权模式、凭据

关键项：

```json
{
  "server": "47.120.45.111,1433",
  "database": "MYT",
  "allowedDatabases": ["MYT", "MYTTEST"],
  "limits": {
    "commandTimeoutSeconds": 60,
    "maxCommandTimeoutSeconds": 300,
    "maxRows": 500
  },
  "connection": { "encrypt": true, "trustServerCertificate": true },
  "sampleData": { "maxRows": 20, "maxBytes": 50000 }
}
```

> `commandTimeoutSeconds` 默认 20 秒对这个库**不够**。跨 POSSellOut(1,133 万) +
> POSSellOutDetail + Organization 的三表聚合，冷缓存实测 20.3 秒。务必配到 60 以上。

## 端点

| 路径 | 说明 |
|---|---|
| `POST /mcp` | MCP streamable-http 端点（需 Bearer） |
| `GET /health` | 健康检查（不鉴权） |
| `GET /readyz` | 就绪检查：验证能否解析到租户凭据（不连库） |

## 与 Skill 的分工

```
┌─────────────────┐      ┌─────────────┐      ┌──────────────┐
│ rainuo-mcp-skill│─────▶│  AI Agent   │─────▶│  rainuo-mcp  │
│ 业务语义/口径/流程│      │ Hermes/Claude│      │ 工具+安全边界 │
└─────────────────┘      └─────────────┘      └──────┬───────┘
                                                      │
                                               ┌──────▼───────┐
                                               │ SQL Server   │
                                               │ MYT (275GB)  │
                                               └──────────────┘
```

| | 负责什么 | 特征 |
|---|---|---|
| **Skill**<br/>[rainuo-mcp-skill](https://github.com/libaoliang34/rainuo-mcp-skill) | 业务词→表的语义、销售额三口径、9 个陷阱的「为什么」、七步工作流、汇报规范 | 纯文档，改一行不用重新部署 |
| **MCP**<br/>本仓库 | 工具能力、只读校验、行数限额、语义 lint | 服务端强制，模型无法绕过 |

**分工原则**：凡「必须强制」的规则，都已在 MCP 的 `inspect_sql` 里做成机器校验；
Skill 只解释「为什么」。文档约束不如代码约束可靠。

两者**独立部署**：Skill 通过 Hermes 的 `skills.external_dirs` 注入，
不需要 MCP 内置。改 Skill 只需更新文件，改 MCP 才需重建容器。

### 闭环验证

Skill 仓库的 `scripts/skill_loop.py` 验证「AI 按 Skill 行动能否拿到正确答案」，
与 MCP 仓库的 `scripts/e2e.py`（验证工具可用性）互补：

| 脚本 | 位置 | 验证什么 | 检查项 |
|---|---|---|---|
| `e2e.py` | 本仓库 | 工具能否调用、安全边界是否生效 | 17 |
| `skill_loop.py` | Skill 仓库 | 按 Skill 指引能否产出正确业务结论 | 18 |

实测闭环结果：

```
门店 TOP1    西安店 2,758,011.31（99,238 单）  与基线一致
实收销售额   171,503,254.32                    与基线 171,320,437.26 一致
陷阱拦截     BROKEN_JOIN / METRIC_TRAP / NEGATIVE_AMOUNT_AS_RETURN / FULL_SCAN_RISK 全命中
诚实边界     客户维度被正确标记为不可用（而非返回误导性 0 行）
```

## 已知限制

- `System.Security.Cryptography.Pkcs` 有已知漏洞告警（GHSA-846f-f764-76mx）。
  该包仅服务于 SqlClient 的 Always Encrypted 信封解析，本服务不启用该特性，
  攻击面不成立。已跟随 SqlClient 最新版本，待上游修复。
- 未实现库存/采购/财务口径，这些业务口径尚未验证。
- 视图与函数源码不可读（账号无 `VIEW DEFINITION`），只能用列名与结果集推断。

## 协议

MIT。上游版权归各自作者所有，见 `NOTICE`。

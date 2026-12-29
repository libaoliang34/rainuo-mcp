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
rainuo-mcp      —— 能做什么、能不能做   （服务端强制，模型无法绕过）
rainuo-db-skill —— 该怎么做             （纯文档，模型可自由读取）
```

MCP 管能力边界与安全，Skill 管业务知识与查询模式。两者独立部署，
Skill 通过 Hermes 的 `skills.external_dirs` 注入，不需要 MCP 内置。

## 已知限制

- `System.Security.Cryptography.Pkcs` 有已知漏洞告警（GHSA-846f-f764-76mx）。
  该包仅服务于 SqlClient 的 Always Encrypted 信封解析，本服务不启用该特性，
  攻击面不成立。已跟随 SqlClient 最新版本，待上游修复。
- 未实现库存/采购/财务口径，这些业务口径尚未验证。
- 视图与函数源码不可读（账号无 `VIEW DEFINITION`），只能用列名与结果集推断。

## 协议

MIT。上游版权归各自作者所有，见 `NOTICE`。

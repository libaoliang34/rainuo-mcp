#!/usr/bin/env python3
"""rainuo-mcp 端到端验收脚本。

对一个已运行的服务实例跑全套业务检查。默认针对本地 docker compose
（http://127.0.0.1:8091），可用环境变量覆盖：

    RAINUO_E2E_URL=http://host:port RAINUO_E2E_TOKEN=xxx python scripts/e2e.py

退出码 0 表示全部通过。
"""
import json
import os
import sys
import urllib.error
import urllib.request

BASE = os.environ.get("RAINUO_E2E_URL", "http://127.0.0.1:8091").rstrip("/")
TOKEN = os.environ.get("RAINUO_E2E_TOKEN", "test-token-12345")
EXPECTED_TOOLS = 26

_sid = None
results = []


def post(payload, session=None):
    headers = {
        "Content-Type": "application/json",
        "Accept": "application/json, text/event-stream",
        "Authorization": f"Bearer {TOKEN}",
    }
    if session:
        headers["Mcp-Session-Id"] = session
    req = urllib.request.Request(
        BASE + "/mcp", data=json.dumps(payload).encode(), headers=headers, method="POST"
    )
    try:
        with urllib.request.urlopen(req, timeout=300) as r:
            return r.status, r.read().decode(), dict(r.headers)
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode(), dict(e.headers)


def parse_sse(body):
    if body.lstrip().startswith("{"):
        try:
            return json.loads(body)
        except Exception:
            return None
    for line in body.splitlines():
        if line.startswith("data:"):
            try:
                return json.loads(line[5:].strip())
            except Exception:
                pass
    return None


def check(name, ok, detail=""):
    results.append((name, ok))
    mark = "[PASS]" if ok else "[FAIL]"
    suffix = f"  {detail}" if detail and not ok else ""
    print(f"{mark} {name}{suffix}")


def call(name, args):
    st, body, _ = post(
        {"jsonrpc": "2.0", "id": 99, "method": "tools/call",
         "params": {"name": name, "arguments": args}},
        _sid,
    )
    r = parse_sse(body)
    if not r or "error" in r:
        return None
    res = r.get("result", {})
    txt = "".join(c.get("text", "") for c in res.get("content", []))
    try:
        return json.loads(txt)
    except Exception:
        return {"_raw": txt[:300], "_isError": res.get("isError")}


def main():
    global _sid

    # ---- initialize ----
    st, body, hdrs = post(
        {"jsonrpc": "2.0", "id": 1, "method": "initialize",
         "params": {"protocolVersion": "2024-11-05", "capabilities": {},
                    "clientInfo": {"name": "e2e", "version": "1"}}}
    )
    _sid = hdrs.get("Mcp-Session-Id") or hdrs.get("mcp-session-id")
    r = parse_sse(body)
    name = (r or {}).get("result", {}).get("serverInfo", {}).get("name")
    check("initialize", st == 200 and name == "rainuo-mcp", f"status={st} name={name}")

    post({"jsonrpc": "2.0", "method": "notifications/initialized", "params": {}}, _sid)

    # ---- tools/list ----
    st, body, _ = post({"jsonrpc": "2.0", "id": 2, "method": "tools/list", "params": {}}, _sid)
    r = parse_sse(body)
    tools = [t["name"] for t in r["result"]["tools"]] if r and "result" in r else []
    check(f"tools/list 返回 {EXPECTED_TOOLS} 个工具", len(tools) == EXPECTED_TOOLS,
          f"实际 {len(tools)}")
    check("search_schema 已暴露", "search_schema" in tools)
    check("inspect_sql 已暴露", "inspect_sql" in tools)
    check("白名单生效（无 query_store 类 DBA 工具）",
          not any("query_store" in t for t in tools))

    # ---- 连接 ----
    d = call("test_connection", {})
    check("test_connection 连到 MYT",
          bool(d) and d.get("databaseName") == "MYT", str(d)[:120] if d else "no result")

    # ---- search_schema ----
    d = call("search_schema", {"keyword": "销售额"})
    top = d["results"][0]["targets"][0] if d and d.get("matchCount") else {}
    check("search_schema '销售额' → POSSellOutDetail.AmountTax",
          top.get("table") == "POSSellOutDetail" and top.get("column") == "AmountTax",
          str(top)[:150])
    check("search_schema 返回真实行数", (top.get("rowCount") or 0) > 0, str(top.get("rowCount")))

    d = call("search_schema", {"keyword": "客户"})
    check("search_schema '客户' 带陷阱提示",
          bool(d) and "0 匹配" in (d["results"][0].get("evidence") or ""),
          str(d)[:150] if d else "no result")

    # ---- inspect_sql ----
    d = call("inspect_sql",
             {"sql": "SELECT COUNT(*) FROM POSSellOutDetail d "
                     "JOIN ORGANIZATIONMATERIELINFO m ON m.MATERIELGUID = d.MaterielGuid"})
    codes = [f["code"] for f in d.get("findings", [])] if d else []
    check("inspect_sql 拦截 BROKEN_JOIN", "BROKEN_JOIN" in codes, str(codes))
    check("inspect_sql 判定 ok=false", bool(d) and d.get("ok") is False)

    d = call("inspect_sql",
             {"sql": "SELECT SUM(h.Amount) FROM POSSellOut h WHERE h.BillDate>'2026-01-01'"})
    codes = [f["code"] for f in d.get("findings", [])] if d else []
    check("inspect_sql 拦截 METRIC_TRAP（主表 Amount）", "METRIC_TRAP" in codes, str(codes))

    # ---- 正确 SQL 不应误报 ----
    d = call("inspect_sql",
             {"sql": "SELECT TOP 10 o.Name, SUM(d.AmountTax) AS amt "
                     "FROM POSSellOut h "
                     "JOIN POSSellOutDetail d ON d.SellOutGuid = h.Guid "
                     "JOIN Organization o ON o.Guid = h.BranchGuid "
                     "WHERE h.BillDate >= '2026-01-01' AND h.BillDate < '2027-01-01' "
                     "GROUP BY o.Name ORDER BY amt DESC"})
    errs = [f for f in (d.get("findings") or []) if f["severity"] == "error"] if d else []
    check("正确 SQL 无 error 级告警", bool(d) and d.get("ok") is True and not errs,
          str(errs)[:200])

    # ---- 真实业务查询 ----
    d = call("run_readonly_query",
             {"sql": "SELECT TOP 3 o.Name AS store, SUM(d.AmountTax) AS amt "
                     "FROM POSSellOut h "
                     "JOIN POSSellOutDetail d ON d.SellOutGuid = h.Guid "
                     "JOIN Organization o ON o.Guid = h.BranchGuid "
                     "WHERE h.BillDate >= '2026-01-01' AND h.BillDate < '2027-01-01' "
                     "GROUP BY o.Name ORDER BY SUM(d.AmountTax) DESC",
              "maxRows": 3, "timeoutSeconds": 240})
    rows = d.get("rows") if d else None
    check("真实业务查询出数（门店 TOP3）", bool(rows), str(d)[:200])
    if rows:
        print(f"       {rows[0]}")

    # ---- 安全拦截 ----
    d = call("run_readonly_query", {"sql": "UPDATE POSSellOut SET BillNo='x' WHERE 1=0"})
    check("写操作被拦截", bool(d) and d.get("errorCode") == "SQL_GUARD_REJECTED",
          str(d)[:150] if d else "no result")

    # ---- 业务口径 ----
    d = call("get_business_rules", {"topic": "sales"})
    check("get_business_rules 返回多个口径",
          bool(d) and len(d.get("salesCalibers", [])) >= 3, str(d)[:150] if d else "no result")

    # ---- 脱敏 ----
    d = call("sample_data", {"table": "Organization", "limit": 2})
    rows = d.get("rows") if d else None
    redacted = any("[REDACTED]" in json.dumps(r, ensure_ascii=False) for r in rows) if rows else False
    check("sample_data 脱敏生效", redacted, "未发现 [REDACTED]")

    print()
    print("=" * 60)
    failed = [n for n, ok in results if not ok]
    print(f"检查项 {len(results)}   失败 {len(failed)}")
    if failed:
        print("[FAIL] 失败项:", failed)
        return 1
    print("[PASS] 全部通过")
    return 0


if __name__ == "__main__":
    sys.exit(main())

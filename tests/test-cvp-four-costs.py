"""Run on the app server as root: CVP SQL/API reconciliation.

Creates one 5-minute deployment test session for an enabled administrator and
deletes it in finally. Business data is queried in read-only transactions.
"""
import hashlib
import json
import math
import os
import secrets
import subprocess
import sys
import urllib.parse
import urllib.request

base = os.environ.get("FINANCE_API_URL", "http://127.0.0.1:5080/api")
token = secrets.token_hex(32)
token_hash = hashlib.sha256(token.encode()).hexdigest()


def request(path):
    req = urllib.request.Request(base + path, headers={"Authorization": "Bearer " + token})
    with urllib.request.urlopen(req, timeout=45) as response:
        return json.load(response)


def query(sql):
    return subprocess.run(["runuser", "-u", "postgres", "--", "psql", "-XAtq",
                           "-v", "ON_ERROR_STOP=1", "-d", "finance"],
                          input=sql, text=True, capture_output=True, check=True).stdout


def close(actual, expected):
    assert actual is not None and math.isclose(actual, expected, rel_tol=2e-6, abs_tol=.05), (actual, expected)


try:
    inserted = query(f'''INSERT INTO app_session(token_hash,user_id,created_at,expires_at,csrf_hash)
        SELECT '{token_hash}', id, now(), now()+interval '5 minutes', '' FROM app_user
        WHERE status='启用' AND role IN ('admin','财务总监') ORDER BY id LIMIT 1 RETURNING 1;''')
    assert inserted.strip() == "1", "No enabled administrator for deployment validation"
    cases = [(month, company) for month in ("2026-05", "2026-06", "2026-08", "none")
             for company in ("all", "机加生产部", "工装组")]
    for period, company in cases:
        # These filters are fixed test cases; no user-supplied SQL identifiers/values.
        sf = "FALSE" if period == "none" else f'''to_char("销售日期",'YYYY-MM')='{period}' '''
        ef = "FALSE" if period == "none" else f'''substring(e."月份",1,4)='{period[:4]}' AND
            COALESCE(substring(e."月份" from '^[0-9]{{4}}-([0-9]{{1,2}})'),
                     substring(e."月份" from '^[0-9]{{4}}([0-9]{{2}})$'))::int={int(period[5:])} '''
        if company != "all":
            sf += f''' AND "公司"='{company}' '''
            ef += f''' AND e."公司"='{company}' '''
        sql = f'''BEGIN READ ONLY;
          SELECT json_build_object(
            'fixed', (SELECT COALESCE(SUM(e."金额"),0) FROM fact_expense e
              JOIN dim_expense_structure d USING ("一级科目","二级科目")
              WHERE {ef} AND d."费用类别" IN ('固定成本','固定费用')),
            'transferred', (SELECT COALESCE(SUM(e."金额"),0) FROM fact_expense e
              JOIN dim_expense_structure d USING ("一级科目","二级科目")
              WHERE {ef} AND d."费用类别" IN ('变动成本','变动费用')),
            'skus', (SELECT COALESCE(json_agg(t),'[]'::json) FROM (
              SELECT "SKU2" AS sku, COALESCE(SUM("有效销售收入"),0)::float8 AS revenue,
                COALESCE(SUM("直接材料"+"委外加工"+"机加人工"+"包装人工"),0)::float8 AS cost,
                COALESCE(SUM("数量"),0)::bigint AS qty
              FROM vw_sales_profit_base WHERE {sf} GROUP BY "SKU2") t));
          ROLLBACK;'''
        expected = json.loads(query(sql))
        rows = expected["skus"]
        body = request("/cvp?" + urllib.parse.urlencode({"period": period, "company": company}))
        assert body["company"] == company
        revenue, cost, qty = (sum(row[key] for row in rows) for key in ("revenue", "cost", "qty"))
        close(body["revenue"], revenue)
        close(body["qty"], qty)
        if "--baseline" in sys.argv:
            close(body["fixedCost"], expected["fixed"])
            close(body["varCost"], cost)
            print(json.dumps({"period": period, "company": company, "oldCost": body["varCost"],
                              "fourCosts": cost, "originalFixed": expected["fixed"],
                              "transferredExpense": expected["transferred"],
                              "result": "BASELINE_PASS"}, ensure_ascii=False))
            continue
        original_fixed = expected["fixed"]
        expected["fixed"] += expected["transferred"]
        close(body["fixedCost"], expected["fixed"])
        assert "variableExpense" not in body
        close(body["varCost"], cost)
        close(body["varCost"] + body["fixedCost"], cost + original_fixed + expected["transferred"])
        cm = revenue - cost
        ratio = cm / revenue if revenue else 0
        unit_cm = cm / qty if qty else 0
        close(body["contribution"], cm)
        close(body["cmRatio"], ratio)
        close(body["unitVar"], cost / qty if qty else 0)
        close(body["operatingProfit"], cm - expected["fixed"])
        if ratio > 0 and expected["fixed"] >= 0:
            close(body["breakevenRev"], expected["fixed"] / ratio)
            if revenue > 0:
                close(body["safetyMargin"], (revenue - expected["fixed"] / ratio) / revenue)
        else:
            assert body["breakevenRev"] is None and body["safetyMargin"] is None
        if unit_cm > 0 and expected["fixed"] >= 0:
            close(body["breakevenQty"], expected["fixed"] / unit_cm)
        else:
            assert body["breakevenQty"] is None
        by_sku = {row["sku"]: row for row in rows}
        assert len(body["skus"]) == len(rows)
        for row in body["skus"]:
            source = by_sku[row["sku2"]]
            close(row["varCost"], source["cost"])
            close(row["cm"], source["revenue"] - source["cost"])
        print(json.dumps({"period": period, "company": company, "revenue": revenue,
                          "fourCosts": cost, "originalFixed": original_fixed,
                          "transferredExpense": expected["transferred"], "fixedCost": body["fixedCost"],
                          "breakevenRev": body["breakevenRev"], "breakevenQty": body["breakevenQty"],
                          "cmRatio": ratio, "skus": len(rows), "result": "PASS"}, ensure_ascii=False))
finally:
    query(f"DELETE FROM app_session WHERE token_hash='{token_hash}';")

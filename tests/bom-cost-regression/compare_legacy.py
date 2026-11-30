"""Compare the real legacy calculator with C# results using TEST_ONLY inputs.
Does not read old production CSVs, write production data, or alter a BOM.
"""
from __future__ import annotations

import hashlib
import importlib
import json
import sys
import types
from decimal import Decimal
from pathlib import Path

sys.dont_write_bytecode = True
if len(sys.argv) != 4:
    raise SystemExit("Usage: compare_legacy.py LEGACY_APP INPUT_JSON OUTPUT_JSON")
legacy_app, input_file, output_file = map(Path, sys.argv[1:])

# Legacy config initializes user data on import. Replace only its unused data
# loading plumbing; import and execute the original parser and calculator intact.
config = types.ModuleType("config")
config.BOM_COLUMN_MAP = {}
config.CSV_DEFINITIONS = {}
def no_file_access(*args, **kwargs):
    raise AssertionError("Legacy file loading is forbidden in controlled comparison")
config.get_csv_path = no_file_access
manager = types.ModuleType("csv_manager")
manager.CSVManager = type("CSVManager", (), {"read_csv": staticmethod(no_file_access)})
sys.modules["config"] = config
sys.modules["csv_manager"] = manager
sys.path.insert(0, str(legacy_app))
parser = importlib.import_module("bom_parser")
legacy = importlib.import_module("cost_calculator")

payload = json.loads(input_file.read_text(encoding="utf-8-sig"), parse_float=Decimal)
TOLERANCE = Decimal("0.000001")

def calculate(test, only_category=None):
    data = test["Data"]
    cd = legacy.CostData()
    cd.material_price = {x["PartNo"]: float(x["Price"]) for x in data["Materials"]}
    cd.process_price = {x["ProcessName"]: float(x["Price"]) for x in data["Rates"]}
    categories = {x["ProcessName"]: x["Category"] for x in data["Rates"]}
    for x in data["Hours"]:
        if only_category is None or categories[x["ProcessName"]] == only_category:
            cd.work_hours.setdefault(x["PartNo"], []).append((x["ProcessName"], float(x["Hours"])))
    part_names = {x["PartNo"]: x["Name"] for x in test["Bom"]}
    for route in data["Routes"]:
        if route["Type"] == "厂内":
            cd.inhouse_process.setdefault(route["PartNo"], set()).add(route["ProcessName"])
        else:
            cd.outsource_map.setdefault(route["PartNo"], []).append((route["ProcessCode"], route["ProcessName"]))
            candidates = [p for p in data["Outsourcing"] if p["ProcessCode"] == route["ProcessCode"]]
            by_name = [p for p in candidates if p["Name"] and p["Name"] == part_names[route["PartNo"]]]
            if by_name:
                assert len(by_name) == 1 and by_name[0]["Method"] == "按件"
                cd.sku_outsource_v2.setdefault(route["PartNo"], {})[route["ProcessCode"]] = float(by_name[0]["Price"])
            else:
                general = [p for p in candidates if not p["Name"]]
                if general:
                    assert len(general) == 1 and general[0]["Method"] == "按重量"
                    cd.outsource_price[route["ProcessName"]] = (general[0]["Unit"], float(general[0]["Price"]))
    cd.sku_weight = {x["PartNo"]: float(x["Weight"]) for x in data["Weights"]}
    cd.mfg_rate = 0.0
    cd.admin_rate = 0.0
    nodes = []
    for i, x in enumerate(test["Bom"]):
        row = {"元件品号": x["PartNo"], "属性": x["Attribute"], "品名": x["Name"], "规格": x["Specification"], "单位": x["Unit"], "组成用量": float(x["Quantity"] or 0), "底数": float(x["BaseQuantity"] or 0), "损耗率%": float(x["LossPercent"] or 0)}
        node = parser.BOMNode(x["SourceRow"], row, x["Level"])
        if x["Parent"] is not None:
            nodes[x["Parent"]].add_child(node)
        nodes.append(node)
    calc = legacy.CostCalculator(cd)
    calc.calculate([nodes[0]])
    return nodes[0], calc.warnings

def rounded(value):
    return Decimal(str(round(value, 6)))

results = []
for test in payload["Tests"]:
    root, warnings = calculate(test)
    machine_root, _ = calculate(test, "机加人工")
    packing_root, _ = calculate(test, "包装人工")
    expected = {
        "材料成本": rounded(root.material_cost),
        "委外加工": rounded(root.outsource_cost),
        "机加人工": rounded(machine_root.labor_cost),
        "包装人工": rounded(packing_root.labor_cost),
        "人工合计": rounded(root.labor_cost),
        "四项合计": rounded(root.material_cost + root.outsource_cost + root.labor_cost),
    }
    actual = {x["Name"]: Decimal(str(x["KnownAmount"])) for x in test["NewResult"]["Categories"]}
    actual["人工合计"] = actual["机加人工"] + actual["包装人工"]
    actual["四项合计"] = sum(actual[name] for name in ["材料成本", "委外加工", "机加人工", "包装人工"])
    checks = [{"Category": name, "Legacy": expected[name], "CSharp": actual[name], "Difference": actual[name] - expected[name], "Passed": abs(actual[name] - expected[name]) <= TOLERANCE} for name in expected]
    passed = test["NewResult"]["Complete"] and all(x["Passed"] for x in checks)
    results.append({"PartNo": test["PartNo"], "Name": test["Name"], "Provenance": test["Provenance"], "Reason": test["Reason"], "DatabaseVersionId": test["DatabaseVersionId"], "DatabaseContentHash": test["DatabaseContentHash"], "SnapshotSha256": test["SnapshotSha256"], "Metrics": test["Metrics"], "Checks": checks, "NewComplete": test["NewResult"]["Complete"], "NewIssues": test["NewResult"]["Issues"], "LegacyWarningCount": len(warnings), "LegacyWarningExamples": warnings[:3], "Passed": passed})
report = {
    "Purpose": "仅验证旧新算法在相同受控输入下是否一致；真实BOM结构，全部金额、工时、重量均为TEST_ONLY模拟数据。不是实际核价，不可发布标准成本。",
    "NoProductionChanges": True,
    "NoHierarchyHoursAggregation": True,
    "Tolerance": str(TOLERANCE),
    "LegacySources": [{"Path": str(legacy_app / name), "Sha256": hashlib.sha256((legacy_app / name).read_bytes()).hexdigest()} for name in ["bom_parser.py", "cost_calculator.py"]],
    "ControlledInputFile": str(input_file),
    "ControlledInputSha256": hashlib.sha256(input_file.read_bytes()).hexdigest(),
    "RealProductCount": payload["RealSampleCount"],
    "TotalScenarioCount": len(results),
    "PassedCount": sum(x["Passed"] for x in results),
    "FailedCount": sum(not x["Passed"] for x in results),
    "Results": results,
}
output_file.write_text(json.dumps(report, ensure_ascii=False, indent=2, default=str), encoding="utf-8")
print(json.dumps({"Report": str(output_file), "Passed": report["PassedCount"], "Failed": report["FailedCount"], "Results": [{"PartNo": x["PartNo"], "Passed": x["Passed"], "FailedChecks": [c for c in x["Checks"] if not c["Passed"]], "Issues": x["NewIssues"]} for x in results]}, ensure_ascii=False, default=str))
raise SystemExit(0 if report["FailedCount"] == 0 else 1)

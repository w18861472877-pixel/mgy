from copy import copy
import os
from pathlib import Path
import re
import sys

PROJECT_ROOT = Path(__file__).resolve().parents[1]
WORKSPACE_ROOT = PROJECT_ROOT.parent
sys.path.insert(0, str(WORKSPACE_ROOT / ".pydeps"))

from openpyxl import load_workbook
from openpyxl.formatting.rule import FormulaRule
from openpyxl.utils import quote_sheetname
from openpyxl.worksheet.datavalidation import DataValidation
from openpyxl.workbook.defined_name import DefinedName


path = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else PROJECT_ROOT / "templates" / "人工工时分摊导入模板.xlsx"
workbook = load_workbook(path)
entry = workbook.worksheets[0]
reconciliation = workbook.worksheets[1]
activities = workbook.worksheets[2]
instructions = workbook["填写说明"]
example = workbook["填写示例（勿导入）"]

activity_code_rows = {
    str(activities.cell(row, 1).value).strip(): row
    for row in range(5, activities.max_row + 1)
    if activities.cell(row, 1).value
}
packaging_normal_row = activity_code_rows.get("PACKAGING_NORMAL")
if packaging_normal_row is None:
    packaging_normal_row = 6
    activities.insert_rows(packaging_normal_row, 1)
    for column in range(1, 8):
        source = activities.cell(5, column)
        target = activities.cell(packaging_normal_row, column)
        target._style = copy(source._style)
        target.number_format = source.number_format
        target.protection = copy(source.protection)
        target.alignment = copy(source.alignment)
    activities.row_dimensions[packaging_normal_row].height = activities.row_dimensions[5].height

packaging_normal_values = [
    "PACKAGING_NORMAL",
    "包装组本组正常生产",
    "否",
    "成品包装人工",
    "包装组",
    "包装组正常生产工时，归入成品包装人工",
    "是",
]
for column, value in enumerate(packaging_normal_values, 1):
    activities.cell(packaging_normal_row, column).value = value
activity_last_row = max(
    row for row in range(5, activities.max_row + 1)
    if activities.cell(row, 1).value
)
if activities.auto_filter.ref:
    activities.auto_filter.ref = f"A4:G{activity_last_row}"

instructions["C5"] = "从薪资表按用工性质分别复制机加组、包装组生产直接人工的总工时和企业负担人工总额。企业负担人工=应发工资+单位社保+单位公积金。"
instructions["C6"] = "在“月度工时分摊”逐项填写机加组正常生产、包装组本组正常生产、返工、支援包装、打样、设备调试、停工待料等实际工时。"
instructions["C9"] = "包装组本组正常生产属于包装薪资基础额，不重复增加包装人工；机加组支援包装的人工需从半成品机加人工转入成品包装人工。"
instructions["A18"] = "• 活动分摊人工 = 同月份、同来源分组、同用工性质的企业负担人工总额 ÷ 对应总出勤工时 × 活动工时"

example["A2"] = "以下为纯演示数据：机加组假设当月总工时 1,000 小时、企业负担人工 40,000 元、标准应耗工时 700 小时；包装组示例另行勾稽。"
for column in range(1, 12):
    source = example.cell(12, column)
    target = example.cell(13, column)
    target._style = copy(source._style)
    target.number_format = source.number_format
    target.protection = copy(source.protection)
    target.alignment = copy(source.alignment)
packaging_example = [
    "2026-07", "包装组", "全部岗位", "正式员工", "生产-直接人工",
    "PACKAGING_NORMAL", "包装组本组正常生产", "包装组", "成品包装工单汇总", 500,
    "属于包装薪资基础额，不重复增加包装人工",
]
for column, value in enumerate(packaging_example, 1):
    example.cell(13, column).value = value

# Keep the reconciliation sheet visible: its formulas provide the monthly totals
# and allocation progress users need while maintaining the detail sheet.
reconciliation.sheet_state = "visible"

entry["A2"] = "只填写黄色可见列：月份、来源分组、用工性质、工时去向、去向班组/项目、分摊工时、备注。其余字段由模板自动处理。"
entry["F4"] = "工时去向编码*"
entry["G4"] = "工时去向*"

# Make the Chinese activity name the user's dropdown and derive the English code
# in a hidden compatibility column used by the current importer.
workbook.defined_names.add(
    DefinedName("ActivityCodes", attr_text=f"{quote_sheetname(activities.title)}!$A$5:$A${activity_last_row}")
)
workbook.defined_names.add(
    DefinedName("ActivityNames", attr_text=f"{quote_sheetname(activities.title)}!$B$5:$B${activity_last_row}")
)

for validation in list(entry.data_validations.dataValidation):
    ranges = str(validation.sqref)
    if any(part[:1] in {"A", "F", "G"} for part in ranges.split()):
        entry.data_validations.dataValidation.remove(validation)
        continue
    # Earlier maintenance templates stopped at row 204. Keep their existing
    # list sources, but make every maintained input column cover row 205 too.
    validation.sqref = re.sub(r"(:\$?[A-Z]+\$?)204\b", r"\g<1>205", ranges)

# Earlier workbooks also embedded row 204 directly in reconciliation formulas.
# Extend those formula ranges to the final editable row so row 205 participates
# in monthly totals and validation too.
for formula_row in reconciliation.iter_rows():
    for cell in formula_row:
        if isinstance(cell.value, str) and cell.value.startswith("="):
            cell.value = re.sub(
                r"(\$[A-Z]+\$5:\$[A-Z]+\$)204\b",
                r"\g<1>205",
                cell.value,
            )

month_validation = DataValidation(
    type="custom",
    formula1='IF(ISNUMBER(A5),YEAR(A5)>=2000,AND(LEN(A5)=7,MID(A5,5,1)="-",ISNUMBER(--LEFT(A5,4)),ISNUMBER(--RIGHT(A5,2)),--RIGHT(A5,2)>=1,--RIGHT(A5,2)<=12))',
    allow_blank=True,
)
month_validation.error = "请输入月份，例如 2026-01；也可以输入 Excel 日期。"
month_validation.errorTitle = "月份格式错误"
month_validation.prompt = "输入 2026-01，模板同时兼容 Excel 自动转换后的日期值。"
month_validation.promptTitle = "月份"
month_validation.showErrorMessage = True
month_validation.showInputMessage = True
entry.add_data_validation(month_validation)
month_validation.add("A5:A205")

activity_validation = DataValidation(type="list", formula1="ActivityNames", allow_blank=True)
activity_validation.error = "请从中文工时去向下拉列表中选择。"
activity_validation.errorTitle = "工时去向无效"
activity_validation.showErrorMessage = True
entry.add_data_validation(activity_validation)
activity_validation.add("G5:G205")

# Recover rows created with the earlier simplified template. A row whose hours
# exactly match the destination group's payroll pool is that group's own normal
# production; a residual packaging row is machining support for packaging.
payroll_pools = set()
for row in range(5, reconciliation.max_row + 1):
    month = reconciliation.cell(row, 1).value
    group = reconciliation.cell(row, 2).value
    employment = reconciliation.cell(row, 4).value
    hours = reconciliation.cell(row, 6).value
    if month and group and employment and isinstance(hours, (int, float)):
        payroll_pools.add((str(month), str(group).strip(), str(employment).strip(), round(float(hours), 6)))

for row in range(5, 206):
    entry.cell(row, 1).number_format = "yyyy-mm"
    month = entry.cell(row, 1).value
    source = entry.cell(row, 2).value
    employment = entry.cell(row, 4).value
    destination = entry.cell(row, 8).value
    hours = entry.cell(row, 10).value
    activity = entry.cell(row, 7).value
    activity_is_formula = isinstance(activity, str) and activity.startswith("=")
    if not month and isinstance(source, str) and source.startswith("=IF(A"):
        entry.cell(row, 2).value = None
    if (month and (not activity or activity_is_formula)
            and destination and employment and isinstance(hours, (int, float))):
        own_pool = (str(month), str(destination).strip(), str(employment).strip(), round(float(hours), 6))
        source_text = str(source or "").strip()
        if source_text and not source_text.startswith("="):
            if source_text == str(destination).strip():
                entry.cell(row, 7).value = "本组正常生产"
            elif source_text == "机加组" and str(destination).strip() == "包装组":
                entry.cell(row, 7).value = "支援包装"
        elif own_pool in payroll_pools:
            entry.cell(row, 2).value = str(destination).strip()
            entry.cell(row, 7).value = "本组正常生产"
        else:
            entry.cell(row, 2).value = "机加组"
            entry.cell(row, 7).value = "支援包装" if str(destination).strip() == "包装组" else "本组正常生产"
    if isinstance(entry.cell(row, 7).value, str) and entry.cell(row, 7).value.startswith("="):
        entry.cell(row, 7).value = None
    if str(entry.cell(row, 2).value or "").strip() == "包装组" and str(entry.cell(row, 7).value or "").strip() in {
        "本组正常生产", "机加正常生产", "机加组本组正常生产"
    }:
        entry.cell(row, 7).value = "包装组本组正常生产"
    entry.cell(row, 3).value = f'=IF(A{row}="","","全部岗位")'
    entry.cell(row, 5).value = f'=IF(A{row}="","","生产-直接人工")'
    entry.cell(row, 6).value = (
        f'=IF(G{row}="","",IF(AND(B{row}="包装组",G{row}="本组正常生产"),"PACKAGING_NORMAL",'
        f'IFERROR(INDEX({quote_sheetname(activities.title)}!$A$5:$A${activity_last_row},'
        f'MATCH(G{row},{quote_sheetname(activities.title)}!$B$5:$B${activity_last_row},0)),"")))'
    )
    # G is now maintained by the user, so give it the same visual treatment as
    # the former editable code column.
    entry.cell(row, 7).fill = copy(entry.cell(row, 6).fill)
    entry.cell(row, 7).font = copy(entry.cell(row, 6).font)
    entry.cell(row, 7).alignment = copy(entry.cell(row, 6).alignment)
    entry.cell(row, 7).border = copy(entry.cell(row, 6).border)
    entry.cell(row, 18).value = (
        f'=IF(F{row}="","",IF(OR(F{row}="PACKAGING_NORMAL",F{row}="PACKAGING_SUPPORT",'
        f'AND(B{row}="包装组",OR(F{row}="MACHINING_NORMAL",F{row}="MACHINING_REWORK"))),'
        f'"成品包装人工",IFERROR(VLOOKUP(F{row},{quote_sheetname(activities.title)}!$A$5:$G${activity_last_row},4,FALSE),"")))'
    )
    entry.cell(row, 19).value = (
        f'=IF(F{row}="","",IF(B{row}<>"机加组","否",'
        f'IFERROR(VLOOKUP(F{row},{quote_sheetname(activities.title)}!$A$5:$G${activity_last_row},3,FALSE),"")))'
    )

# Only six columns remain visible to maintain. Hidden columns retain compatible
# defaults/formulas so no database or import schema change is required.
for column in ("C", "E", "F", "I", "L"):
    entry.column_dimensions[column].hidden = True
entry.column_dimensions["B"].hidden = False

for column, width in {"A": 14, "B": 15, "D": 15, "G": 22, "H": 24, "J": 15, "K": 32}.items():
    entry.column_dimensions[column].width = width

entry.freeze_panes = "A5"
entry.auto_filter.ref = "A4:L205"
entry.sheet_view.showGridLines = False

status_rules = []
for conditional_format, rules in list(entry.conditional_formatting._cf_rules.items()):
    if str(conditional_format.sqref) in {"P5:P204", "P5:P205", "Q5:Q204", "Q5:Q205"}:
        if not status_rules:
            status_rules = [copy(rule) for rule in rules]
        del entry.conditional_formatting._cf_rules[conditional_format]
for rule in status_rules:
    rule.formula = [formula.replace("$P5", "$Q5") for formula in (rule.formula or [])]
    entry.conditional_formatting.add("Q5:Q205", rule)

workbook.calculation.fullCalcOnLoad = True
workbook.calculation.forceFullCalc = True
workbook.calculation.calcMode = "auto"
workbook.properties.creator = "财务经营分析系统"
workbook.properties.lastModifiedBy = "财务经营分析系统"

temporary = path.with_suffix(".tmp.xlsx")
workbook.save(temporary)
os.replace(temporary, path)
print(path)

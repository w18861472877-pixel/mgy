from __future__ import annotations

from copy import copy
from pathlib import Path
import os
import sys

PROJECT_ROOT = Path(__file__).resolve().parents[1]
ROOT = PROJECT_ROOT.parent
sys.path.insert(0, str(ROOT / ".pydeps"))

from openpyxl import load_workbook
from openpyxl.worksheet.cell_range import CellRange


DICTIONARY = ROOT / "数据字典_机加工厂.xlsx"
TABLE_MAPPING = ROOT / "表名对照.xlsx"


def labor_allocation_row_count() -> int:
    template = PROJECT_ROOT / "templates" / "人工工时分摊导入模板.xlsx"
    if not template.exists():
        return 0
    workbook = load_workbook(template, read_only=True, data_only=False)
    try:
        sheet = workbook.worksheets[0]
        return sum(
            1
            for row in range(5, sheet.max_row + 1)
            if sheet.cell(row, 1).value not in (None, "")
            and sheet.cell(row, 2).value not in (None, "")
            and sheet.cell(row, 10).value not in (None, "")
        )
    finally:
        workbook.close()

TABLES = [
    {
        "table": "fact_labor_allocation",
        "file_name": "人工工时分摊导入模板",
        "business_name": "月度人工工时分摊",
        "type": "事实表",
        "rows": labor_allocation_row_count(),
        "purpose": "按月、来源班组和用工性质记录人工工时去向；与薪资工时勾稽，用于机加效率分母及机加/包装人工成本重分配",
    },
    {
        "table": "dim_labor_activity",
        "file_name": "系统内置人工活动字典",
        "business_name": "人工工时去向字典",
        "type": "字典表",
        "rows": 10,
        "purpose": "定义工时去向编码、成本归属、是否计入机加作业效率分母及直接产出属性",
    },
]


FACT_FIELDS = [
    ("月份", "工时所属月份", "2026-06", "格式 YYYY-MM；与 fact_payroll 按月份勾稽"),
    ("来源分组", "工时所属班组", "机加组 / 包装组 / 其他", "关联 fact_payroll.分组；影响小时人工成本与成本归属"),
    ("来源岗位", "工时所属岗位或汇总岗位", "全部岗位 / 激光 / 折弯", "关联 fact_payroll.岗位；模板默认全部岗位"),
    ("用工性质", "工时对应的用工来源", "正式员工 / 劳务派遣 / 临时用工 / 其他", "与 fact_payroll 同月份、同用工性质分别勾稽；历史默认正式员工，派遣用工/派遣员工兼容统一为劳务派遣"),
    ("来源归集", "薪资成本归集类别", "生产-直接人工 / 制费-间接人工", "关联 fact_payroll.归集；生产分析使用生产-直接人工"),
    ("工时去向编码", "人工活动/工时去向编码", "MACHINING_NORMAL / PACKAGING_NORMAL / PACKAGING_SUPPORT", "外键：dim_labor_activity.工时去向编码"),
    ("去向班组/项目", "实际服务的班组或项目", "机加组 / 包装组 / 打样项目", "本组生产填本组；跨组支援填实际去向"),
    ("SKU/工单/样品项目", "可选的具体产品、工单或样品项目", "C1818 / WO20260701", "可空；用于进一步追溯人工去向"),
    ("分摊工时", "分配到该工时去向的小时数", "300.00", "必须大于 0；同一月份＋来源组＋用工性质应与薪资总工时勾稽"),
    ("备注", "异常、其他活动或补充说明", "停机待料 2 小时", "OTHER/UNALLOCATED 等情形建议必填"),
    ("来源单据", "工时分摊的原始单据或依据", "工时统计表-2026-06", "可空；用于数据追溯"),
    ("录入人", "分摊数据录入或导入人员", "成本会计", "审计追溯字段"),
    ("更新时间", "数据最后更新时间", "2026-07-16 16:30:00", "当前数据库字段为 text；由导入模板或系统记录"),
]


DIM_FIELDS = [
    ("工时去向编码", "人工活动唯一编码", "MACHINING_NORMAL", "主键；被 fact_labor_allocation.工时去向编码引用"),
    ("工时去向", "工时活动中文名称", "机加正常生产 / 包装组本组正常生产 / 包装支援", "用于模板中文下拉和分析展示"),
    ("成本归属", "该活动的默认人工成本归属", "半成品机加人工 / 成品包装人工 / 试制打样", "PACKAGING_NORMAL 明确归入成品包装人工；PACKAGING_SUPPORT 为机加支援转入"),
    ("计入机加作业效率分母", "是否作为机加生产效率的实际作业工时", "是 / 否", "仅机加正常生产、机加返工等机加作业活动计入"),
    ("直接产出", "该活动是否直接形成当期产出", "是 / 否", "用于区分正常生产与返工、支援及间接活动"),
    ("排序", "工时去向展示顺序", "10 / 20 / 30", "数值越小越靠前"),
    ("说明", "工时活动的业务口径说明", "机加组支援包装组的直接人工工时", "供填报、校验和分析解释使用"),
]


def copy_row_style(ws, source_row: int, target_row: int, max_col: int) -> None:
    for col in range(1, max_col + 1):
        source = ws.cell(source_row, col)
        target = ws.cell(target_row, col)
        target._style = copy(source._style)
        target.number_format = source.number_format
        target.protection = copy(source.protection)
        target.alignment = copy(source.alignment)
    ws.row_dimensions[target_row].height = ws.row_dimensions[source_row].height


def insert_rows_preserving_merges(ws, index: int, amount: int) -> None:
    merged = [CellRange(str(item)) for item in ws.merged_cells.ranges]
    for item in list(ws.merged_cells.ranges):
        ws.unmerge_cells(str(item))
    ws.insert_rows(index, amount)
    for item in merged:
        if item.min_row >= index:
            item.shift(row_shift=amount)
        elif item.max_row >= index:
            item.max_row += amount
        ws.merge_cells(str(item))


def upsert_mapping_sheet(ws) -> None:
    existing = {
        str(ws.cell(row, 1).value): row
        for row in range(5, ws.max_row + 1)
        if ws.cell(row, 1).value
    }
    missing = [item for item in TABLES if item["table"] not in existing]
    if missing:
        payroll_row = next(
            row for row in range(5, ws.max_row + 1)
            if ws.cell(row, 1).value == "fact_payroll"
        )
        ws.insert_rows(payroll_row + 1, len(missing))
        # Use the existing fact/dictionary rows as style donors.
        fact_style_row = payroll_row
        dictionary_style_row = next(
            row for row in range(5, ws.max_row + 1)
            if ws.cell(row, 1).value == "dim_outsourcing_weight"
        )
        for offset, item in enumerate(missing, 1):
            target = payroll_row + offset
            copy_row_style(ws, fact_style_row if item["type"] == "事实表" else dictionary_style_row, target, 5)
        existing = {
            str(ws.cell(row, 1).value): row
            for row in range(5, ws.max_row + 1)
            if ws.cell(row, 1).value
        }
        for offset, item in enumerate(missing, 1):
            existing[item["table"]] = payroll_row + offset

    for item in TABLES:
        row = existing.get(item["table"])
        if row is None:
            raise RuntimeError(f"未能插入表名对照：{item['table']}")
        values = [item["table"], item["file_name"], item["business_name"], item["type"], item["rows"]]
        for col, value in enumerate(values, 1):
            ws.cell(row, col).value = value


def recreate_detail_sheet(workbook, name: str, title: str, table_type: str, grain: str,
                          purpose: str, relations: str, notice: str, fields: list[tuple[str, str, str, str]],
                          key_fields: set[str]) -> None:
    if name in workbook.sheetnames:
        workbook.remove(workbook[name])
    template = workbook["fact_payroll"]
    ws = workbook.copy_worksheet(template)
    ws.title = name
    last_row = 10 + len(fields)
    if ws.max_row > last_row:
        ws.delete_rows(last_row + 1, ws.max_row - last_row)

    ws["A1"] = title
    ws["A3"] = "表类型"
    ws["B3"] = table_type
    ws["A4"] = "数据粒度"
    ws["B4"] = grain
    ws["A5"] = "主要用途"
    ws["B5"] = purpose
    ws["A6"] = "关联表"
    ws["B6"] = relations
    ws["A7"] = "特别提示"
    ws["B7"] = notice
    ws["A9"] = "字段清单"
    for col, value in enumerate(["字段名", "业务含义", "取值 / 示例", "备注"], 1):
        ws.cell(10, col).value = value

    normal_style = copy(workbook["fact_payroll"]["A15"]._style)
    key_style = copy(workbook["fact_payroll"]["A11"]._style)
    for offset, field in enumerate(fields, 11):
        for col, value in enumerate(field, 1):
            ws.cell(offset, col).value = value
        ws.cell(offset, 1)._style = copy(key_style if field[0] in key_fields else normal_style)
    ws.freeze_panes = "A11"


def update_dictionary() -> None:
    workbook = load_workbook(DICTIONARY)

    directory = workbook["目录"]
    existing_rows = {
        str(directory.cell(row, 1).value): row
        for row in range(1, directory.max_row + 1)
        if directory.cell(row, 1).value
    }
    missing = [item for item in TABLES if item["table"] not in existing_rows]
    if missing:
        insert_at = 26
        insert_rows_preserving_merges(directory, insert_at, len(missing))
        for offset, item in enumerate(missing):
            row = insert_at + offset
            copy_row_style(directory, 25, row, 5)
            for col, value in enumerate(
                [item["table"], item["business_name"], item["type"], item["purpose"], item["rows"]], 1
            ):
                directory.cell(row, col).value = value

    # Refresh values and the section count, including idempotent reruns.
    directory["A19"] = "② 机加生产成本、人工成本与效率 · 7 张"
    for row in range(20, directory.max_row + 1):
        if directory.cell(row, 1).value == "fact_payroll":
            directory.cell(row, 4).value = "按月、岗位/班组和用工性质提供出勤总工时与企业人工成本；作为分摊勾稽池和小时人工成本来源，无分摊或未通过逐池勾稽时回退为效率分母"
            break
    for item in TABLES:
        for row in range(20, directory.max_row + 1):
            if directory.cell(row, 1).value == item["table"]:
                values = [item["table"], item["business_name"], item["type"], item["purpose"], item["rows"]]
                for col, value in enumerate(values, 1):
                    directory.cell(row, col).value = value
                break

    upsert_mapping_sheet(workbook["表名对照"])

    domain = workbook["业务域地图"]
    for row in range(1, domain.max_row + 1):
        domain_name = str(domain.cell(row, 1).value or "")
        if domain_name.startswith("② 机加生产"):
            domain.cell(row, 2).value = "fact_semi_finished_receipt、fact_labor_allocation"
            domain.cell(row, 3).value = "dim_standard_hours（标准工时）、dim_labor_activity（工时去向/效率分母）、dim_product、dim_warehouse、dim_date"
        elif domain_name.startswith("⑤ 人力成本"):
            domain.cell(row, 2).value = "fact_payroll、fact_labor_allocation"
            domain.cell(row, 3).value = "dim_labor_activity（工时去向/成本归属）、dim_date；按月份＋来源分组＋用工性质与薪资勾稽"

    # Keep the related payroll definition aligned with the newly added
    # employment-type pool and allocation-first efficiency rule.
    payroll = workbook["fact_payroll"]
    payroll["B4"] = "1 行 = 1 个月 × 1 个用工性质 × 1 个岗位/班组"
    payroll["B5"] = "工资、企业负担人工成本与出勤总工时；为人工工时分摊提供按月份＋来源分组＋用工性质的勾稽池和小时人工成本"
    payroll["B6"] = "fact_labor_allocation（月份＋分组/岗位＋用工性质＋归集）、fact_semi_finished_receipt（标准工时 vs 分摊后机加作业工时）、dim_date"
    payroll["B7"] = "总工时是出勤勾稽池；只有月份＋用工性质池内分摊差异不超过容差时，机加效率分母才取正常生产＋返工工时；无分摊、缺薪资或待核对池回退到本表总工时"
    payroll_fields = [payroll.cell(row, 1).value for row in range(11, payroll.max_row + 1)]
    if "用工性质" not in payroll_fields:
        payroll.insert_rows(12, 1)
        copy_row_style(payroll, 11, 12, 4)
        payroll.cell(12, 1).value = "用工性质"
        payroll.cell(12, 2).value = "人员用工来源"
        payroll.cell(12, 3).value = "正式员工 / 劳务派遣 / 临时用工 / 其他"
        payroll.cell(12, 4).value = "与 fact_labor_allocation 同月份、同用工性质匹配；历史空值按正式员工解释"
    for row in range(11, payroll.max_row + 1):
        if payroll.cell(row, 1).value == "总工时":
            payroll.cell(row, 4).value = "出勤勾稽池；只有月份＋用工性质池内分摊差异不超过容差时，机加效率分母才取正常生产＋返工工时；无分摊、缺薪资或待核对池回退本字段"
            break

    recreate_detail_sheet(
        workbook,
        "fact_labor_allocation",
        "fact_labor_allocation    ·    人工工时分摊（人工工时分摊导入模板）",
        "事实表（月度人工工时分摊）",
        "1 行 = 1 个月 × 1 个用工性质 × 1 个来源分组/岗位 × 1 个工时去向 × 1 个去向班组/项目",
        "将薪资总工时和企业负担人工成本按实际活动重新分配；计算机加效率分母、包装支援人工，并勾稽包装组本组正常生产及打样/间接人工",
        "fact_payroll（月份＋来源分组＋来源岗位＋用工性质＋来源归集）、dim_labor_activity（工时去向编码）、dim_date（月份）",
        "同一勾稽池分摊工时须与薪资总工时配平，用工性质不可互相抵销；当前表无主键/唯一约束，追加导入须防重复；机加效率与成本重分配只消费机加组生产直接人工分摊，包装组 PACKAGING_NORMAL 用于薪资基础额内部去向与勾稽，不重复增加包装人工",
        FACT_FIELDS,
        {"月份", "来源分组", "来源岗位", "用工性质", "来源归集", "工时去向编码"},
    )
    recreate_detail_sheet(
        workbook,
        "dim_labor_activity",
        "dim_labor_activity    ·    人工工时去向字典",
        "字典表（人工活动维度）",
        "1 行 = 1 个工时去向/人工活动编码",
        "统一人工工时去向、默认成本归属、机加效率分母标识及直接产出属性，为分摊模板和生产成本分析提供规则",
        "fact_labor_allocation（工时去向编码）",
        "编码是稳定关联键，不应随意修改；包装组本组正常生产使用 PACKAGING_NORMAL，成本归入成品包装人工；机加组支援包装使用 PACKAGING_SUPPORT；生产接口的机加效率仍只消费机加组来源分摊",
        DIM_FIELDS,
        {"工时去向编码"},
    )

    temporary = DICTIONARY.with_suffix(".tmp.xlsx")
    workbook.save(temporary)
    os.replace(temporary, DICTIONARY)


def update_table_mapping() -> None:
    workbook = load_workbook(TABLE_MAPPING)
    upsert_mapping_sheet(workbook["表名对照"])
    temporary = TABLE_MAPPING.with_suffix(".tmp.xlsx")
    workbook.save(temporary)
    os.replace(temporary, TABLE_MAPPING)


if __name__ == "__main__":
    update_dictionary()
    update_table_mapping()
    print(DICTIONARY)
    print(TABLE_MAPPING)

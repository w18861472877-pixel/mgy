BEGIN;

CREATE TABLE IF NOT EXISTS dim_labor_activity (
    "工时去向编码" text PRIMARY KEY,
    "工时去向" text NOT NULL,
    "成本归属" text NOT NULL,
    "计入机加作业效率分母" boolean NOT NULL DEFAULT false,
    "直接产出" boolean NOT NULL DEFAULT false,
    "排序" integer NOT NULL DEFAULT 0,
    "说明" text NOT NULL DEFAULT ''
);

INSERT INTO dim_labor_activity(
    "工时去向编码", "工时去向", "成本归属", "计入机加作业效率分母", "直接产出", "排序", "说明")
VALUES
    ('MACHINING_NORMAL', '机加正常生产', '半成品机加人工', true,  true,  10, '正常机加生产工时'),
    ('PACKAGING_NORMAL', '包装组本组正常生产', '成品包装人工', false, true, 15, '包装组正常生产工时，归入成品包装人工'),
    ('MACHINING_REWORK', '机加返工',     '半成品机加人工', true,  false, 20, '返工、返修等机加工时'),
    ('PACKAGING_SUPPORT','包装支援',     '成品包装人工',   false, false, 30, '机加组支援包装组的直接人工工时'),
    ('SAMPLE_TRIAL',     '打样/试制',     '试制打样',       false, false, 40, '样品、试制等没有当期直接入库产出的工时'),
    ('EQUIPMENT_SETUP',  '换型/调机',     '机加间接工时',   false, false, 50, '换型、调机、工装准备工时'),
    ('IDLE_WAIT',        '待料/待机',     '机加间接工时',   false, false, 60, '待料、设备停机等等待工时'),
    ('TRAINING',         '培训',          '机加间接工时',   false, false, 70, '培训及技能提升工时'),
    ('OTHER',            '其他',          '其他人工',       false, false, 80, '无法归入既有类别的工时'),
    ('UNALLOCATED',      '未分摊',        '待分摊人工',     false, false, 90, '用于补齐当月出勤工时的未分摊部分')
ON CONFLICT ("工时去向编码") DO UPDATE SET
    "工时去向" = EXCLUDED."工时去向",
    "成本归属" = EXCLUDED."成本归属",
    "计入机加作业效率分母" = EXCLUDED."计入机加作业效率分母",
    "直接产出" = EXCLUDED."直接产出",
    "排序" = EXCLUDED."排序",
    "说明" = EXCLUDED."说明";

CREATE TABLE IF NOT EXISTS fact_labor_allocation (
    "月份" text NOT NULL CHECK ("月份" ~ '^\d{4}-(0[1-9]|1[0-2])$'),
    "来源分组" text NOT NULL CHECK (btrim("来源分组") <> ''),
    "来源岗位" text NOT NULL DEFAULT '全部岗位' CHECK (btrim("来源岗位") <> ''),
    "用工性质" text NOT NULL DEFAULT '正式员工' CHECK (btrim("用工性质") <> ''),
    "来源归集" text NOT NULL DEFAULT '生产-直接人工' CHECK (btrim("来源归集") <> ''),
    "工时去向编码" text NOT NULL REFERENCES dim_labor_activity("工时去向编码"),
    "去向班组/项目" text NOT NULL DEFAULT '' CHECK (btrim("去向班组/项目") <> ''),
    "SKU/工单/样品项目" text,
    "分摊工时" numeric(14,2) NOT NULL CHECK ("分摊工时" > 0),
    "备注" text,
    "来源单据" text,
    "录入人" text,
    "更新时间" text
);

CREATE INDEX IF NOT EXISTS idx_labor_allocation_month_source
    ON fact_labor_allocation("月份", "来源分组", "来源归集");
CREATE INDEX IF NOT EXISTS idx_labor_allocation_activity
    ON fact_labor_allocation("工时去向编码");

COMMENT ON TABLE dim_labor_activity IS '人工工时去向字典：定义效率分母与人工成本归属规则';
COMMENT ON TABLE fact_labor_allocation IS '月度人工工时分摊：记录直接人工实际耗费在生产、支援、打样及间接活动的工时';
COMMENT ON COLUMN fact_labor_allocation."用工性质" IS '与薪资明细用工性质对应：正式员工、劳务派遣、临时用工或其他；历史数据默认正式员工';

COMMIT;

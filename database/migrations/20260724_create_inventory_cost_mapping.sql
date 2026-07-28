-- 成品、半成品库存品号到标准成本编码的版本化映射。
-- 原材料不进入本表，继续使用来源进销存/库龄金额。
-- 映射、成品 SKU 主数据与成本表不要求 SKU 数量一致；成本目标暂缺不阻止映射先导入。
CREATE TABLE IF NOT EXISTS public.dim_inventory_cost_mapping (
    "库存类别" text NOT NULL,
    "库存品号" text NOT NULL,
    "库存品名" text,
    "标准成本编码" text NOT NULL,
    "生效日期" date NOT NULL,
    "失效日期" date,
    "状态" text NOT NULL DEFAULT '启用',
    "备注" text,
    CONSTRAINT dim_inventory_cost_mapping_category_ck
        CHECK (btrim("库存类别") IN ('成品', '半成品')),
    CONSTRAINT dim_inventory_cost_mapping_item_ck
        CHECK (btrim("库存品号") <> ''),
    CONSTRAINT dim_inventory_cost_mapping_cost_code_ck
        CHECK (btrim("标准成本编码") <> ''),
    CONSTRAINT dim_inventory_cost_mapping_status_ck
        CHECK (btrim("状态") IN ('启用', '停用')),
    CONSTRAINT dim_inventory_cost_mapping_date_ck
        CHECK ("失效日期" IS NULL OR "失效日期" > "生效日期")
);

CREATE UNIQUE INDEX IF NOT EXISTS idx_inventory_cost_mapping_version
    ON public.dim_inventory_cost_mapping ("库存类别", "库存品号", "生效日期");

CREATE INDEX IF NOT EXISTS idx_inventory_cost_mapping_lookup
    ON public.dim_inventory_cost_mapping ("库存类别", "库存品号", "状态", "生效日期" DESC);

CREATE INDEX IF NOT EXISTS idx_inventory_cost_mapping_cost_code
    ON public.dim_inventory_cost_mapping ("库存类别", "标准成本编码", "状态");

COMMENT ON TABLE public.dim_inventory_cost_mapping IS
    '库存标准成本映射：只需覆盖实际库存事实品号；成品映射 fact_standard_cost.SKU2，半成品映射 fact_semi_finished_cost.元件品号；目标成本可随后补齐';
COMMENT ON COLUMN public.dim_inventory_cost_mapping."库存类别" IS
    '仅允许成品或半成品；原材料不进入映射';
COMMENT ON COLUMN public.dim_inventory_cost_mapping."库存品号" IS
    '来自库龄表、成品进销存或半成品进销存的品号';
COMMENT ON COLUMN public.dim_inventory_cost_mapping."库存品名" IS
    '来源库存品名，仅用于人工核对，不参与成本表匹配';
COMMENT ON COLUMN public.dim_inventory_cost_mapping."标准成本编码" IS
    '成品填写目标 SKU2，半成品填写目标元件品号；允许先于对应成本表维护，缺口由数据质量检查提示';
COMMENT ON COLUMN public.dim_inventory_cost_mapping."生效日期" IS
    '映射开始生效日期，使用半开区间 [生效日期,失效日期)';
COMMENT ON COLUMN public.dim_inventory_cost_mapping."失效日期" IS
    '为空表示长期有效；填写时必须晚于生效日期';
COMMENT ON COLUMN public.dim_inventory_cost_mapping."状态" IS
    '启用或停用；只有启用记录参与库存标准成本计算';

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'financeapp') THEN
        GRANT SELECT, INSERT, UPDATE, DELETE, TRUNCATE
            ON TABLE public.dim_inventory_cost_mapping TO financeapp;
    END IF;
END
$$;

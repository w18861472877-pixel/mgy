BEGIN;

CREATE TABLE IF NOT EXISTS dim_item_master (
    "品号" text PRIMARY KEY,
    "品名" text NOT NULL DEFAULT '',
    "工时底数" numeric,
    "规格" text,
    "固定前置天数" numeric,
    "主要仓库" text,
    "品号类别编码" text NOT NULL,
    "品号类别名称" text NOT NULL,
    "存货分类" text NOT NULL,
    "品号属性" text,
    CONSTRAINT dim_item_master_item_ck CHECK (btrim("品号") <> ''),
    CONSTRAINT dim_item_master_category_ck CHECK (btrim("品号类别编码") <> ''),
    CONSTRAINT dim_item_master_inventory_type_ck CHECK ("存货分类" IN ('原材料','半成品','成品','其他'))
);

CREATE INDEX IF NOT EXISTS idx_item_master_inventory_type
    ON dim_item_master("存货分类","品号");
CREATE INDEX IF NOT EXISTS idx_item_master_category_code
    ON dim_item_master("品号类别编码");

COMMENT ON TABLE dim_item_master IS
    'ERP品号主数据；品号类别编码来自ERP品号信息“会计”列，用于无仓库库龄按品号判定原材料、半成品、成品或其他';
COMMENT ON COLUMN dim_item_master."主要仓库" IS
    'ERP物理主仓编码，仅表示主要存放仓库，不用于判定存货分类';
COMMENT ON COLUMN dim_item_master."品号类别编码" IS
    'ERP品号类别编码；兼容来源列名“会计”';
COMMENT ON COLUMN dim_item_master."存货分类" IS
    '库存分析四分类：原材料、半成品、成品、其他；由品号类别编码导入时派生';

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'financeapp') THEN
        GRANT SELECT, INSERT, UPDATE, DELETE, TRUNCATE
            ON TABLE dim_item_master TO financeapp;
    END IF;
END
$$;

COMMIT;

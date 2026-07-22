BEGIN;

CREATE TABLE IF NOT EXISTS dim_product_price (
    "SKU" text NOT NULL,
    "SKU2" text,
    "公司" text NOT NULL DEFAULT '全部',
    "未税单价" numeric(18,6) NOT NULL CHECK ("未税单价" >= 0),
    "生效日期" date NOT NULL,
    "失效日期" date,
    "价格版本" text NOT NULL DEFAULT '',
    "状态" text NOT NULL DEFAULT '启用',
    "备注" text,
    CONSTRAINT dim_product_price_pk PRIMARY KEY ("SKU", "公司", "生效日期"),
    CONSTRAINT dim_product_price_date_ck CHECK ("失效日期" IS NULL OR "失效日期" > "生效日期")
);

CREATE INDEX IF NOT EXISTS idx_product_price_sku2_date
    ON dim_product_price("SKU2", "公司", "生效日期" DESC);
CREATE INDEX IF NOT EXISTS idx_product_price_active
    ON dim_product_price("SKU", "公司", "状态", "生效日期" DESC);

COMMENT ON TABLE dim_product_price IS '成品销售价格历史：按成品SKU、公司和生效期间维护不含税基准价';
COMMENT ON COLUMN dim_product_price."公司" IS '全部表示通用价格；存在具体公司价格时优先匹配具体公司';
COMMENT ON COLUMN dim_product_price."价格版本" IS '写入销售快照，用于追溯当时采用的价格版本';

-- 兼容从仍含价格列的旧版 dim_product 升级；新版主数据不再保存价格，故使用动态 SQL。
DO $migration$
BEGIN
    IF EXISTS (
        SELECT 1 FROM information_schema.columns
        WHERE table_schema='public' AND table_name='dim_product' AND column_name='未税单价'
    ) THEN
        EXECUTE $seed$
            INSERT INTO dim_product_price("SKU", "SKU2", "公司", "未税单价", "生效日期", "价格版本", "状态", "备注")
            SELECT btrim("SKU"), NULLIF(btrim("SKU2"), ''), '全部', "未税单价", DATE '1900-01-01', 'PRODUCT-INIT', '启用',
                   '由成品SKU原未税单价迁移；正式启用后请维护实际生效日期'
            FROM dim_product
            WHERE COALESCE(btrim("SKU"), '') <> '' AND "未税单价" IS NOT NULL
              AND NOT EXISTS (SELECT 1 FROM dim_product_price)
            ON CONFLICT ("SKU", "公司", "生效日期") DO NOTHING
        $seed$;
    END IF;
END
$migration$;

ALTER TABLE fact_sales ADD COLUMN IF NOT EXISTS "收入来源" text NOT NULL DEFAULT '历史导入';
ALTER TABLE fact_sales ADD COLUMN IF NOT EXISTS "价格版本" text;
ALTER TABLE fact_sales ADD COLUMN IF NOT EXISTS "价格匹配状态" text NOT NULL DEFAULT '历史数据未追溯';

COMMENT ON COLUMN fact_sales."收入来源" IS '实际收入、成交单价计算、价格表估算或历史导入';
COMMENT ON COLUMN fact_sales."价格版本" IS '自动定价时匹配的销售价格版本';
COMMENT ON COLUMN fact_sales."价格匹配状态" IS '已匹配、未匹配基准价、无需匹配或历史数据未追溯';

COMMIT;

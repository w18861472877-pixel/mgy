BEGIN;

ALTER TABLE fact_standard_cost
    ADD COLUMN IF NOT EXISTS "生效日期" date NOT NULL DEFAULT DATE '1900-01-01',
    ADD COLUMN IF NOT EXISTS "失效日期" date,
    ADD COLUMN IF NOT EXISTS "成本版本" text NOT NULL DEFAULT 'STANDARD-INIT',
    ADD COLUMN IF NOT EXISTS "状态" text NOT NULL DEFAULT '启用',
    ADD COLUMN IF NOT EXISTS "备注" text;

ALTER TABLE fact_sales
    ADD COLUMN IF NOT EXISTS "成本版本" text,
    ADD COLUMN IF NOT EXISTS "成本匹配状态" text NOT NULL DEFAULT '历史数据未追溯';

DO $$ BEGIN
    IF NOT EXISTS (SELECT 1 FROM pg_constraint WHERE conname='fact_standard_cost_date_ck') THEN
        ALTER TABLE fact_standard_cost ADD CONSTRAINT fact_standard_cost_date_ck
            CHECK ("失效日期" IS NULL OR "失效日期">"生效日期");
    END IF;
END $$;

CREATE UNIQUE INDEX IF NOT EXISTS idx_standard_cost_sku_date
    ON fact_standard_cost("SKU2","生效日期")
    WHERE COALESCE(TRIM("SKU2"),'')<>'';

CREATE INDEX IF NOT EXISTS idx_standard_cost_active
    ON fact_standard_cost("SKU2","状态","生效日期" DESC);

CREATE TABLE IF NOT EXISTS app_sales_cost_recalculation_log (
    id bigserial PRIMARY KEY,
    period text NOT NULL,
    company text NOT NULL,
    matched_rows bigint NOT NULL DEFAULT 0,
    unmatched_rows bigint NOT NULL DEFAULT 0,
    previous_cost numeric NOT NULL DEFAULT 0,
    recalculated_cost numeric NOT NULL DEFAULT 0,
    performed_by text NOT NULL DEFAULT '',
    backup_file text NOT NULL DEFAULT '',
    performed_at timestamptz NOT NULL DEFAULT now()
);

COMMIT;

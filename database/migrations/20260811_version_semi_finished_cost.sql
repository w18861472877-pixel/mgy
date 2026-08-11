BEGIN;

ALTER TABLE public.fact_semi_finished_cost
    ADD COLUMN IF NOT EXISTS "生效日期" date NOT NULL DEFAULT DATE '1900-01-01',
    ADD COLUMN IF NOT EXISTS "失效日期" date;

DO $$
BEGIN
    IF NOT EXISTS (
        SELECT 1 FROM pg_constraint
        WHERE conname = 'fact_semi_finished_cost_date_ck'
          AND conrelid = 'public.fact_semi_finished_cost'::regclass
    ) THEN
        ALTER TABLE public.fact_semi_finished_cost
            ADD CONSTRAINT fact_semi_finished_cost_date_ck
            CHECK ("失效日期" IS NULL OR "失效日期" > "生效日期");
    END IF;
END
$$;

CREATE INDEX IF NOT EXISTS idx_semi_finished_cost_effective
    ON public.fact_semi_finished_cost ("元件品号", "生效日期" DESC);

COMMENT ON COLUMN public.fact_semi_finished_cost."生效日期" IS
    '半成品 BOM 成本版本开始生效日期，使用半开区间 [生效日期,失效日期)；历史数据初始化为 1900-01-01';
COMMENT ON COLUMN public.fact_semi_finished_cost."失效日期" IS
    '半成品 BOM 成本版本失效日期；为空表示长期有效，填写时必须晚于生效日期';

COMMIT;

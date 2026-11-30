BEGIN;
ALTER TABLE dim_standard_hours ADD COLUMN IF NOT EXISTS "工序编号" text;
COMMENT ON COLUMN dim_standard_hours."工序编号" IS '匹配品号工艺路线的工艺编号；历史空编号按工序名称匹配';
COMMIT;

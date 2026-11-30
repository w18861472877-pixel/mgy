-- 独立于产品类别的细分品类；历史记录留空，后续从成品 SKU 文件维护。
ALTER TABLE IF EXISTS dim_product ADD COLUMN IF NOT EXISTS "品类" text;
COMMENT ON COLUMN dim_product."品类" IS '成品细分品类，与产品类别独立维护；缺失时分析归为未分类';

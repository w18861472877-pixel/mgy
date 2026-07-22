BEGIN;

-- 成品生产入库产值已切换为按入库日期读取 dim_product_price。
-- 价格历史已由上一迁移初始化后，成品主数据仅保留身份与分类字段。
ALTER TABLE IF EXISTS dim_product
    DROP COLUMN IF EXISTS "未税单价",
    DROP COLUMN IF EXISTS "易飞含税价";

COMMENT ON TABLE dim_product IS
    '成品SKU主数据：仅维护SKU、SKU2、品号、中文名和产品类别；销售价格统一维护在dim_product_price';

COMMIT;

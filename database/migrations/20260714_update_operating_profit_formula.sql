BEGIN;

UPDATE app_metric_target
SET "口径说明" = '费用率 = (营业税金及附加 + 管理费用 + 销售费用 + 财务费用) / 营业收入；四项均在营业利润前扣减',
    "更新时间" = CURRENT_TIMESTAMP
WHERE "指标编码" = 'expense_ratio';

UPDATE app_metric_target
SET "口径说明" = '净利润 = 营业利润 - 资产减值损失 + 营业外收入 - 营业外支出；净利率 = 净利润 / 营业收入',
    "更新时间" = CURRENT_TIMESTAMP
WHERE "指标编码" = 'net_margin';

COMMIT;

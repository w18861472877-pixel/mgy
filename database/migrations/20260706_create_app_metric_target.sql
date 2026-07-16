CREATE TABLE IF NOT EXISTS public.app_metric_target (
    "指标编码" text NOT NULL,
    "指标名称" text NOT NULL,
    "目标值" double precision NOT NULL,
    "比较方向" text NOT NULL,
    "权重分" double precision NOT NULL,
    "适用公司" text NOT NULL DEFAULT 'all',
    "适用期间" text NOT NULL DEFAULT 'all',
    "口径说明" text,
    "更新时间" timestamp NOT NULL DEFAULT now(),
    CONSTRAINT app_metric_target_pk PRIMARY KEY ("指标编码", "适用公司", "适用期间"),
    CONSTRAINT app_metric_target_direction_ck CHECK ("比较方向" IN ('gte', 'lte'))
);

COMMENT ON TABLE public.app_metric_target IS '经营健康分目标配置表：按指标/公司/期间维护目标比率和权重';
COMMENT ON COLUMN public.app_metric_target."指标编码" IS '稳定指标编码，如 gross_margin、net_margin、expense_ratio、outsourcing_ratio';
COMMENT ON COLUMN public.app_metric_target."指标名称" IS '前端展示名称';
COMMENT ON COLUMN public.app_metric_target."目标值" IS '目标比率，小数表示，如 0.10 = 10%';
COMMENT ON COLUMN public.app_metric_target."比较方向" IS 'gte 表示越高越好，lte 表示越低越好';
COMMENT ON COLUMN public.app_metric_target."权重分" IS '健康分中该指标满分';
COMMENT ON COLUMN public.app_metric_target."适用公司" IS 'all 表示全部公司，也可填具体公司/事业部';
COMMENT ON COLUMN public.app_metric_target."适用期间" IS 'all 表示全部期间，也可填 YYYY 或 YYYY-MM';
COMMENT ON COLUMN public.app_metric_target."口径说明" IS '指标业务口径说明';

INSERT INTO public.app_metric_target
("指标编码", "指标名称", "目标值", "比较方向", "权重分", "适用公司", "适用期间", "口径说明")
VALUES
('gross_margin', '毛利率', 0.10, 'gte', 30, 'all', 'all', '管理用毛利率 = (营业收入 - 四项订单成本 - 制造费用) / 营业收入；基于标准成本加价 20% 的代工口径，管理用目标先定 10%'),
('net_margin', '净利率', 0.04, 'gte', 30, 'all', 'all', '净利润 = 营业利润 - 资产减值损失 + 营业外收入 - 营业外支出；净利率 = 净利润 / 营业收入'),
('expense_ratio', '费用率', 0.08, 'lte', 20, 'all', 'all', '费用率 = (营业税金及附加 + 管理费用 + 销售费用 + 财务费用) / 营业收入；四项均在营业利润前扣减'),
('outsourcing_ratio', '委外占比', 0.18, 'lte', 20, 'all', 'all', '委外占比 = 委外加工 / 营业收入；目标按用户确认定为 18%')
ON CONFLICT ("指标编码", "适用公司", "适用期间") DO UPDATE SET
    "指标名称" = EXCLUDED."指标名称",
    "目标值" = EXCLUDED."目标值",
    "比较方向" = EXCLUDED."比较方向",
    "权重分" = EXCLUDED."权重分",
    "口径说明" = EXCLUDED."口径说明",
    "更新时间" = now();

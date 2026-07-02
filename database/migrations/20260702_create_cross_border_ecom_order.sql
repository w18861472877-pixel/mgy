CREATE TABLE IF NOT EXISTS public.fact_cross_border_ecom_order (
    id bigserial PRIMARY KEY,
    "订单时间" varchar(50),
    "订单号" varchar(100) NOT NULL,
    "平台" varchar(50),
    "店铺" varchar(100),
    "站点" varchar(50),
    "国家" varchar(50),
    "公司" varchar(100),
    "业务域" varchar(50) DEFAULT 'cross_border_ecommerce',
    "渠道" varchar(50) DEFAULT '跨境电商',
    "商品编码" varchar(100),
    "商品名称" varchar(200),
    "规格" varchar(100),
    "数量" int4 DEFAULT 0,
    "币种" varchar(20),
    "汇率" float8 DEFAULT 1,
    "销售金额_原币" float8 DEFAULT 0,
    "销售金额" float8 DEFAULT 0,
    "商品成本" float8 DEFAULT 0,
    "平台佣金" float8 DEFAULT 0,
    "广告费" float8 DEFAULT 0,
    "物流费" float8 DEFAULT 0,
    "仓储费" float8 DEFAULT 0,
    "税费" float8 DEFAULT 0,
    "退款金额" float8 DEFAULT 0,
    "实收金额" float8 DEFAULT 0,
    "毛利" float8 DEFAULT 0,
    "订单状态" varchar(50),
    "仓库" varchar(100),
    "物流单号" varchar(100),
    "备注" text,
    "创建时间" timestamp DEFAULT now()
);

CREATE UNIQUE INDEX IF NOT EXISTS ux_fact_cross_border_ecom_order_order_no
    ON public.fact_cross_border_ecom_order ("订单号");

CREATE INDEX IF NOT EXISTS ix_fact_cross_border_ecom_order_time
    ON public.fact_cross_border_ecom_order ("订单时间");

CREATE INDEX IF NOT EXISTS ix_fact_cross_border_ecom_order_platform_shop
    ON public.fact_cross_border_ecom_order ("平台", "店铺");

CREATE INDEX IF NOT EXISTS ix_fact_cross_border_ecom_order_company
    ON public.fact_cross_border_ecom_order ("公司");

COMMENT ON TABLE public.fact_cross_border_ecom_order IS '跨境电商订单明细事实表';
COMMENT ON COLUMN public.fact_cross_border_ecom_order."业务域" IS '固定为 cross_border_ecommerce，用于和工厂端数据区分';
COMMENT ON COLUMN public.fact_cross_border_ecom_order."销售金额" IS '折算为人民币后的销售金额';
COMMENT ON COLUMN public.fact_cross_border_ecom_order."销售金额_原币" IS '平台订单原币金额';
COMMENT ON COLUMN public.fact_cross_border_ecom_order."毛利" IS '销售金额 - 商品成本 - 平台佣金 - 广告费 - 物流费 - 仓储费 - 税费 - 退款金额';

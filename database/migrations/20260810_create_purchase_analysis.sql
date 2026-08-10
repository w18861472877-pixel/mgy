BEGIN;

CREATE TABLE IF NOT EXISTS fact_purchase_detail (
    "供应商编号" text,
    "供应商简称" text,
    "验收/退货日" text,
    "品号" text,
    "供应商品号" text,
    "品名" text,
    "规格" text,
    "异动别" text,
    "验收/退货单号" text,
    "验收数量" numeric(20,6),
    "验退数量" numeric(20,6),
    "计价/退货数量" numeric(20,6),
    "单位" text,
    "小单位" text,
    "币种" text,
    "汇率" numeric(20,8),
    "单价" numeric(20,8),
    "原币税前金额" numeric(20,6),
    "采购单号" text,
    "供应商单号" text,
    "交货仓库" text,
    "采购人员" text,
    "开票" text,
    "暂不付款" text,
    "备注" text,
    "原币税额" numeric(20,6),
    "本币税前金额" numeric(20,6),
    "本币税额" numeric(20,6),
    "验收包装数量" numeric(20,6),
    "验退包装数量" numeric(20,6),
    "包装数量" numeric(20,6),
    "包装单位" text,
    "扣款说明" text,
    "发票号码" text,
    "已开票数量" numeric(20,6),
    "原币金额" numeric(20,6),
    "本币金额" numeric(20,6),
    "破坏数量" numeric(20,6),
    "报废数量" numeric(20,6),
    "破坏包装数量" numeric(20,6),
    "报废包装数量" numeric(20,6),
    "退货数量" numeric(20,6),
    "类型" text
);

COMMENT ON TABLE fact_purchase_detail IS '采购验收/退货逐笔明细；用于跨月采购价格和供应商趋势分析';
COMMENT ON COLUMN fact_purchase_detail."本币税前金额" IS '采购分析主金额口径；退货行通常为负数';
COMMENT ON COLUMN fact_purchase_detail."计价/退货数量" IS '带符号计价数量；正向验收未税加权单价的分母';
COMMENT ON COLUMN fact_purchase_detail."单价" IS '来源单据含税单价；跨月未税价格分析不直接使用';

CREATE INDEX IF NOT EXISTS idx_purchase_detail_date ON fact_purchase_detail ("验收/退货日");
CREATE INDEX IF NOT EXISTS idx_purchase_detail_supplier ON fact_purchase_detail ("供应商编号");
CREATE INDEX IF NOT EXISTS idx_purchase_detail_item ON fact_purchase_detail ("品号");
CREATE INDEX IF NOT EXISTS idx_purchase_detail_warehouse ON fact_purchase_detail ("交货仓库");
CREATE INDEX IF NOT EXISTS idx_purchase_detail_supplier_item_date
    ON fact_purchase_detail ("供应商编号", "品号", "验收/退货日");

DO $$
BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname='financeapp') THEN
        GRANT SELECT,INSERT,UPDATE,DELETE,TRUNCATE ON TABLE fact_purchase_detail TO financeapp;
    END IF;
END
$$;

COMMIT;

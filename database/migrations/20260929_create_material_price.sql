BEGIN;

CREATE TABLE IF NOT EXISTS dim_material_price (
    "单别" text NOT NULL CHECK (btrim("单别") <> ''),
    "单号" text NOT NULL CHECK (btrim("单号") <> ''),
    "核价日期" date NOT NULL,
    "供应商编号" text NOT NULL CHECK (btrim("供应商编号") <> ''),
    "币种" text NOT NULL CHECK (btrim("币种") <> ''),
    "单头审核码" text,
    "单头备注" text,
    "单头含税" text,
    "打印" text,
    "单据日期" date,
    "审核者" text,
    "签核状态" text,
    "传送次数" text,
    "EBC汇出码" text,
    "EBC核价单号" text,
    "EBC核价版本" text,
    "来源码" text,
    "明细单别" text NOT NULL CHECK (btrim("明细单别") <> ''),
    "明细单号" text NOT NULL CHECK (btrim("明细单号") <> ''),
    "序号" text NOT NULL CHECK (btrim("序号") <> ''),
    "品号" text NOT NULL CHECK (btrim("品号") <> ''),
    "品名" text,
    "规格" text,
    "供应商品号" text,
    "分量计价" text,
    "计价单位" text NOT NULL CHECK (btrim("计价单位") <> ''),
    "单价" numeric(18,6) NOT NULL CHECK ("单价" >= 0 AND "单价" < 1000000000000),
    "明细审核码" text,
    "明细备注" text,
    "明细含税" text,
    "生效日" date NOT NULL,
    "失效日" date,
    "小单位" text,
    "原生效日" date,
    "原单价" numeric(18,6) CHECK ("原单价" >= 0 AND "原单价" < 1000000000000),
    PRIMARY KEY ("单别", "单号", "序号"),
    CHECK ("单别" = "明细单别" AND "单号" = "明细单号"),
    CHECK ("失效日" IS NULL OR "失效日" >= "生效日")
);
CREATE INDEX IF NOT EXISTS idx_material_price_lookup ON dim_material_price ("品号", "供应商编号", "生效日");
COMMENT ON TABLE dim_material_price IS '材料核价单；粒度为单别×单号×序号，采购核价原币参考价格；保留单头/明细税与审核标记，不自动参与实际采购金额或未税价格计算';
COMMENT ON COLUMN dim_material_price."单别" IS '核价单单头单别';
COMMENT ON COLUMN dim_material_price."单号" IS '核价单单头单号';
COMMENT ON COLUMN dim_material_price."核价日期" IS '核价日期';
COMMENT ON COLUMN dim_material_price."供应商编号" IS '供应商编码';
COMMENT ON COLUMN dim_material_price."币种" IS '来源币种，不自动换算';
COMMENT ON COLUMN dim_material_price."单头审核码" IS '单头审核码，按源值保留';
COMMENT ON COLUMN dim_material_price."单头备注" IS '单头备注';
COMMENT ON COLUMN dim_material_price."单头含税" IS '单头含税标记，Y 不等于未税';
COMMENT ON COLUMN dim_material_price."打印" IS '来源打印标记/次数';
COMMENT ON COLUMN dim_material_price."单据日期" IS '单据日期';
COMMENT ON COLUMN dim_material_price."审核者" IS '来源审核者';
COMMENT ON COLUMN dim_material_price."签核状态" IS '来源签核状态，不预设已审核';
COMMENT ON COLUMN dim_material_price."传送次数" IS '来源传送次数';
COMMENT ON COLUMN dim_material_price."EBC汇出码" IS 'EBC 汇出标记';
COMMENT ON COLUMN dim_material_price."EBC核价单号" IS 'EBC 核价单号';
COMMENT ON COLUMN dim_material_price."EBC核价版本" IS 'EBC 核价版本';
COMMENT ON COLUMN dim_material_price."来源码" IS '来源码';
COMMENT ON COLUMN dim_material_price."明细单别" IS '明细单别，须与单头一致';
COMMENT ON COLUMN dim_material_price."明细单号" IS '明细单号，须与单头一致';
COMMENT ON COLUMN dim_material_price."序号" IS '单据行序号，文本保留前导零';
COMMENT ON COLUMN dim_material_price."品号" IS '材料品号';
COMMENT ON COLUMN dim_material_price."品名" IS '材料品名';
COMMENT ON COLUMN dim_material_price."规格" IS '材料规格';
COMMENT ON COLUMN dim_material_price."供应商品号" IS '供应商自己的品号';
COMMENT ON COLUMN dim_material_price."分量计价" IS '分量计价标记，保留源值';
COMMENT ON COLUMN dim_material_price."计价单位" IS '核价对应计价单位';
COMMENT ON COLUMN dim_material_price."单价" IS '原币单位核价；含税口径待结合标记确认';
COMMENT ON COLUMN dim_material_price."明细审核码" IS '明细审核码，按源值保留';
COMMENT ON COLUMN dim_material_price."明细备注" IS '明细备注';
COMMENT ON COLUMN dim_material_price."明细含税" IS '明细含税标记，空值不推断为未税';
COMMENT ON COLUMN dim_material_price."生效日" IS '价格生效日期';
COMMENT ON COLUMN dim_material_price."失效日" IS '价格失效日期；不早于生效日';
COMMENT ON COLUMN dim_material_price."小单位" IS '来源小单位字段，保留文本';
COMMENT ON COLUMN dim_material_price."原生效日" IS '变更前生效日期';
COMMENT ON COLUMN dim_material_price."原单价" IS '变更前原币单位核价';
DO $$ BEGIN
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname='financeapp') THEN
        GRANT SELECT, INSERT, UPDATE, DELETE, TRUNCATE ON dim_material_price TO financeapp;
    END IF;
    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname='finance_ai_reader') THEN
        GRANT SELECT ON dim_material_price TO finance_ai_reader;
    END IF;
END $$;
COMMIT;

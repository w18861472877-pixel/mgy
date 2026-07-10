CREATE TABLE IF NOT EXISTS public.dim_expense_structure (
    "一级科目" text NOT NULL,
    "二级科目" text NOT NULL,
    "费用类别" text NOT NULL,
    "借贷方向" text NOT NULL,
    "核算科目编码" text NOT NULL,
    CONSTRAINT dim_expense_structure_subject_unique UNIQUE ("一级科目", "二级科目"),
    CONSTRAINT dim_expense_structure_code_unique UNIQUE ("核算科目编码")
);

COMMENT ON TABLE public.dim_expense_structure IS '费用结构维度表：定义一级/二级科目的费用类别、借贷方向和核算科目编码';
COMMENT ON COLUMN public.dim_expense_structure."一级科目" IS '一级费用/成本科目，如生产成本、制造费用、管理费用';
COMMENT ON COLUMN public.dim_expense_structure."二级科目" IS '二级明细科目，用于关联 fact_expense 的二级科目';
COMMENT ON COLUMN public.dim_expense_structure."费用类别" IS '费用管理分类，如变动成本、固定成本、固定费用、变动费用、损益';
COMMENT ON COLUMN public.dim_expense_structure."借贷方向" IS '会计借贷方向，借/贷';
COMMENT ON COLUMN public.dim_expense_structure."核算科目编码" IS '管理会计核算科目编码';

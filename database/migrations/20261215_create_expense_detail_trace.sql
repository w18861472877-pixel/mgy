-- 期间费用凭证与易飞存货单据发生明细追溯 + 科目/单别映射字典
-- 说明：
-- 1. 新增 dim_expense_mapping（多对一映射：易飞总账科目/存货单别 -> 管理利润表 事业部+一级科目+二级科目）
-- 2. 新增 fact_expense_detail（凭证流水 + 存货领料/辅材/报废/工艺损耗明细，保留来源成本与标准重算成本）
-- 3. 显式授权给 financeapp 与 finance_runtime（NOINHERIT），严禁授予 PUBLIC 或 finance_ai_reader。

BEGIN;

CREATE TABLE IF NOT EXISTS public.dim_expense_mapping (
    "来源类型" text NOT NULL,
    "适用公司" text NOT NULL DEFAULT '全部',
    "来源编码" text NOT NULL,
    "来源名称" text,
    "匹配方式" text NOT NULL DEFAULT '精确',
    "目标公司" text,
    "一级科目" text NOT NULL,
    "二级科目" text NOT NULL,
    "金额方向" text NOT NULL DEFAULT '借减贷',
    "状态" text NOT NULL DEFAULT '启用',
    "备注" text,
    CONSTRAINT dim_expense_mapping_pk PRIMARY KEY ("来源类型", "适用公司", "来源编码"),
    CONSTRAINT dim_expense_mapping_source_type_ck CHECK (
        btrim("来源类型") IN ('总账科目', '库存交易单别', '采购辅材', '报废单', '工艺转移损耗')
    ),
    CONSTRAINT dim_expense_mapping_code_ck CHECK (btrim("来源编码") <> ''),
    CONSTRAINT dim_expense_mapping_match_mode_ck CHECK (btrim("匹配方式") IN ('精确', '前缀')),
    CONSTRAINT dim_expense_mapping_amount_dir_ck CHECK (
        btrim("金额方向") IN ('借减贷', '贷减借', '收益正向', '标准成本耗用', '标准成本收益', '未税采购额')
    ),
    CONSTRAINT dim_expense_mapping_status_ck CHECK (btrim("状态") IN ('启用', '停用')),
    CONSTRAINT dim_expense_mapping_structure_fk FOREIGN KEY ("一级科目", "二级科目")
        REFERENCES public.dim_expense_structure ("一级科目", "二级科目")
);

CREATE INDEX IF NOT EXISTS idx_expense_mapping_lookup
    ON public.dim_expense_mapping ("来源类型", "状态", "适用公司", "匹配方式");

COMMENT ON TABLE public.dim_expense_mapping IS
    '费用科目与易飞单据映射字典：将总账科目编号及存货子系统单别映射到管理利润表一级/二级科目与事业部';
COMMENT ON COLUMN public.dim_expense_mapping."来源类型" IS '总账科目 / 库存交易单别 / 采购辅材 / 报废单 / 工艺转移损耗';
COMMENT ON COLUMN public.dim_expense_mapping."适用公司" IS '适用导入事业部；全部表示通用规则';
COMMENT ON COLUMN public.dim_expense_mapping."来源编码" IS '易飞科目编号（如5101003、6403009）、存货单别（1101/1102/1103/1190/1191）或固定单据码';
COMMENT ON COLUMN public.dim_expense_mapping."匹配方式" IS '精确优先于前缀，同为前缀时按编码长度降序匹配';
COMMENT ON COLUMN public.dim_expense_mapping."目标公司" IS '非空时强制归属该事业部（如5101012/5101022自动拆给工装组）；为空则归属导入所选事业部';
COMMENT ON COLUMN public.dim_expense_mapping."金额方向" IS '借减贷 / 贷减借 / 收益正向 / 标准成本耗用 / 标准成本收益 / 未税采购额';

CREATE TABLE IF NOT EXISTS public.fact_expense_detail (
    "明细ID" bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    "月份" text NOT NULL,
    "公司" text NOT NULL,
    "一级科目" text NOT NULL,
    "二级科目" text NOT NULL,
    "数据来源" text NOT NULL,
    "业务日期" text,
    "单据或凭证号" text,
    "来源编码" text,
    "来源名称" text,
    "摘要或原因" text,
    "对方单位或仓库" text,
    "品号" text,
    "品名" text,
    "规格" text,
    "单位" text,
    "数量" numeric(18,4),
    "来源单价" numeric(18,6),
    "来源金额" numeric(18,2),
    "存货分类" text,
    "标准成本编码" text,
    "标准单位成本" numeric(18,6),
    "成本计价方式" text NOT NULL,
    "核算金额" numeric(18,2) NOT NULL,
    "来源文件" text NOT NULL,
    "来源行号" integer NOT NULL,
    "导入批次号" text NOT NULL,
    "导入时间" timestamptz NOT NULL DEFAULT now(),
    "导入人" text NOT NULL,
    CONSTRAINT fact_expense_detail_month_ck CHECK (btrim("月份") <> ''),
    CONSTRAINT fact_expense_detail_company_ck CHECK (btrim("公司") <> ''),
    CONSTRAINT fact_expense_detail_source_ck CHECK (
        btrim("数据来源") IN ('总账凭证', '库存交易单', '生产辅材验收', '报废单', '工艺转移损耗')
    ),
    CONSTRAINT fact_expense_detail_structure_fk FOREIGN KEY ("一级科目", "二级科目")
        REFERENCES public.dim_expense_structure ("一级科目", "二级科目")
);

CREATE INDEX IF NOT EXISTS idx_expense_detail_drill
    ON public.fact_expense_detail ("月份", "公司", "一级科目", "二级科目");

CREATE INDEX IF NOT EXISTS idx_expense_detail_company_source
    ON public.fact_expense_detail ("公司", "月份", "数据来源");

CREATE INDEX IF NOT EXISTS idx_expense_detail_batch
    ON public.fact_expense_detail ("导入批次号");

COMMENT ON TABLE public.fact_expense_detail IS
    '期间费用发生明细：记录易飞总账凭证流水与存货单据物料明细，导入确认后自动聚合刷新 fact_expense，支持管理利润表穿透与 AI 追因';
COMMENT ON COLUMN public.fact_expense_detail."月份" IS '费用归属月末日期（如 2026-11-30），与 fact_expense.月份 一致';
COMMENT ON COLUMN public.fact_expense_detail."公司" IS '归属事业部：机加生产部 / 工装组 / 时氪';
COMMENT ON COLUMN public.fact_expense_detail."数据来源" IS '总账凭证 / 库存交易单 / 生产辅材验收 / 报废单 / 工艺转移损耗';
COMMENT ON COLUMN public.fact_expense_detail."来源金额" IS '易飞原始单据或凭证金额（元）';
COMMENT ON COLUMN public.fact_expense_detail."成本计价方式" IS '总账发生额 / 未税采购额 / 原材料沿用来源成本 / 其他类别沿用来源成本 / 成品标准成本重算 / 半成品标准成本重算';
COMMENT ON COLUMN public.fact_expense_detail."核算金额" IS '最终计入管理利润表 fact_expense 的权威金额（元）';

-- 预置已确认的易飞总账科目与存货单别映射规则（通过关联 dim_expense_structure 保证外键与口径严格一致）
WITH seed(source_type, apply_company, source_code, source_name, match_mode, target_company, l1_hint, l2_name, amount_dir, remark) AS (
    VALUES
    -- 制造费用（通用 / 机加生产部）
    ('总账科目', '全部', '5101026', '制造费用-模具工装', '精确', NULL, '制造费用', '模具工装', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101003', '制造费用-易耗品', '精确', NULL, '制造费用', '生产工具及耗材', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101007', '制造费用-机物料消耗', '精确', NULL, '制造费用', '生产工具及耗材', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101019', '制造费用-生产工具', '精确', NULL, '制造费用', '生产工具及耗材', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101014', '制造费用-维保费', '精确', NULL, '制造费用', '维修费', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101006', '制造费用-福利费', '精确', NULL, '制造费用', '福利费', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101009', '制造费用-样品', '精确', NULL, '制造费用', '打样领料', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101004', '制造费用-水电费', '精确', NULL, '制造费用', '水电费', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101005', '制造费用-折旧费', '精确', NULL, '制造费用', '折旧', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101016', '制造费用-装修费摊销', '精确', NULL, '制造费用', '摊销', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101015', '制造费用-房租摊销', '精确', NULL, '制造费用', '房租', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101018', '制造费用-燃料及动力', '精确', NULL, '制造费用', '气体', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101001', '制造费用-职工薪酬', '精确', NULL, '制造费用', '人工', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101002', '制造费用-社保', '精确', NULL, '制造费用', '人工', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101013', '制造费用-住房公积金', '精确', NULL, '制造费用', '人工', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101027', '制造费用-生产辅材', '精确', NULL, '制造费用', '生产辅材', '借减贷', '机加制造费用'),
    ('总账科目', '全部', '5101028', '制造费用-生产损耗', '精确', NULL, '制造费用', '生产损耗', '借减贷', '机加制造费用'),
    -- 制造费用（工装组专属科目：自动归属工装组）
    ('总账科目', '全部', '5101012', '制造费用-工装耗材及工具', '精确', '工装组', '制造费用', '生产工具及耗材', '借减贷', '工装组专属制造费用'),
    ('总账科目', '全部', '5101022', '制造费用-工装组维保费', '精确', '工装组', '制造费用', '维修费', '借减贷', '工装组专属制造费用'),
    -- 管理费用
    ('总账科目', '全部', '6602001', '管理费用-社会保险', '精确', NULL, '管理费用', '工资', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602002', '管理费用-住房公积金', '精确', NULL, '管理费用', '工资', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602003', '管理费用-职工薪酬', '精确', NULL, '管理费用', '工资', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602005', '管理费用-办公费', '精确', NULL, '管理费用', '办公费', '借减贷', '管理费用'),
    ('总账科目', '全部', '66020190109', '管理费用-研发办公相关', '精确', NULL, '管理费用', '办公费', '借减贷', '管理费用'),
    ('总账科目', '全部', '66020190111', '管理费用-研发办公相关', '精确', NULL, '管理费用', '办公费', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602236', '管理费用-办公相关', '精确', NULL, '管理费用', '办公费', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602014', '管理费用-办公相关', '精确', NULL, '管理费用', '办公费', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602004', '管理费用-快递费', '精确', NULL, '管理费用', '办公费', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602007', '管理费用-交通费', '精确', NULL, '管理费用', '差旅费', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602017', '管理费用-差旅费', '精确', NULL, '管理费用', '差旅费', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602008', '管理费用-加油费', '精确', NULL, '管理费用', '加油费', '借减贷', '管理费用'),
    ('总账科目', '全部', '660224', '管理费用-招待费', '前缀', NULL, '管理费用', '招待费', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602226', '管理费用-职工教育经费', '精确', NULL, '管理费用', '培训费', '借减贷', '已确认归入培训费'),
    ('总账科目', '全部', '6602006', '管理费用-职工福利', '精确', NULL, '管理费用', '福利费', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602013', '管理费用-房租', '精确', NULL, '管理费用', '管房租', '借减贷', '管理费用'),
    ('总账科目', '全部', '660223', '管理费用-装修费摊销', '前缀', NULL, '管理费用', '管摊销', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602018', '管理费用-折旧费', '精确', NULL, '管理费用', '管折旧', '借减贷', '管理费用'),
    ('总账科目', '全部', '6602009', '管理费用-样品费', '精确', NULL, '管理费用', '打样费', '借减贷', '管理费用'),
    ('总账科目', '全部', '66020190112', '管理费用-研发费用-自主研发项目-打样费', '精确', NULL, '管理费用', '打样费', '借减贷', '已确认归入打样费'),
    -- 销售 / 财务 / 税金 / 营业外
    ('总账科目', '全部', '6601003', '销售费用-运输费', '精确', NULL, '', '运输费', '借减贷', '运输费'),
    ('总账科目', '全部', '6601009', '销售费用-售后', '精确', NULL, '', '售后', '借减贷', '售后'),
    ('总账科目', '全部', '6603001', '财务费用-手续费', '精确', NULL, '', '手续费', '借减贷', '手续费'),
    ('总账科目', '全部', '6403009', '税金及附加-印花税', '精确', NULL, '营业税金及附加', '印花税', '借减贷', '精确匹配优先于6403前缀'),
    ('总账科目', '全部', '6403', '税金及附加-附加税', '前缀', NULL, '营业税金及附加', '附加税', '借减贷', '前缀兜底城建及附加税'),
    ('总账科目', '全部', '6602237', '税金及附加-其他税费', '精确', NULL, '营业税金及附加', '其他税费', '借减贷', '其他税费'),
    ('总账科目', '全部', '6602233', '税金及附加-其他税费', '精确', NULL, '营业税金及附加', '其他税费', '借减贷', '其他税费'),
    ('总账科目', '全部', '605105', '其他业务收入-废料收入', '精确', NULL, '', '废料收入', '收益正向', '废料收入'),
    ('总账科目', '全部', '1190', '盘盈调整', '精确', NULL, '', '盘盈', '收益正向', '盘盈'),
    ('总账科目', '全部', '1191', '盘亏调整', '精确', NULL, '', '盘亏', '借减贷', '盘亏'),
    ('总账科目', '全部', '1801', '报废单明细', '精确', NULL, '', '报废', '借减贷', '报废'),
    -- 易飞存货子系统单据映射
    ('库存交易单别', '全部', '1101', '费用领料单', '精确', NULL, '制造费用', '生产工具及耗材', '标准成本耗用', '易飞1101费用领料单'),
    ('库存交易单别', '全部', '1102', '开发领料', '精确', NULL, '管理费用', '打样费', '标准成本耗用', '易飞1102开发领料'),
    ('库存交易单别', '全部', '1103', '售后领料', '精确', NULL, '', '售后', '标准成本耗用', '易飞1103售后领料'),
    ('库存交易单别', '全部', '1190', '盘盈调整单', '精确', NULL, '', '盘盈', '标准成本收益', '易飞1190盘盈调整单'),
    ('库存交易单别', '全部', '1191', '盘亏调整单', '精确', NULL, '', '盘亏', '标准成本耗用', '易飞1191盘亏调整单'),
    ('采购辅材', '全部', 'PURCHASE_AUX', '生产辅材采购验收', '精确', NULL, '制造费用', '生产辅材', '未税采购额', '易飞3401生产辅材验收明细'),
    ('报废单', '全部', 'SCRAP_1801', '库存报废单明细', '精确', NULL, '', '报废', '标准成本耗用', '易飞1801报废单明细（含时氪拍照报废均归机加生产部）'),
    ('工艺转移损耗', '全部', 'TRANSFER_SCRAP', '工艺转移厂内工序报废', '精确', NULL, '制造费用', '生产损耗', '标准成本耗用', '易飞工艺转移表工作中心报废行')
)
INSERT INTO public.dim_expense_mapping (
    "来源类型", "适用公司", "来源编码", "来源名称", "匹配方式", "目标公司",
    "一级科目", "二级科目", "金额方向", "状态", "备注"
)
SELECT
    s.source_type,
    s.apply_company,
    s.source_code,
    s.source_name,
    s.match_mode,
    s.target_company,
    ds."一级科目",
    ds."二级科目",
    s.amount_dir,
    '启用',
    s.remark
FROM seed s
JOIN LATERAL (
    SELECT d."一级科目", d."二级科目"
    FROM public.dim_expense_structure d
    WHERE (s.l1_hint <> '' AND d."一级科目" = s.l1_hint AND d."二级科目" = s.l2_name)
       OR (s.l1_hint = '' AND d."二级科目" = s.l2_name)
    ORDER BY d."核算科目编码"
    LIMIT 1
) ds ON true
ON CONFLICT ("来源类型", "适用公司", "来源编码") DO NOTHING;

-- 显式授权运行账号（兼容本机 financeapp 与云端 NOINHERIT 的 finance_runtime）；严禁授权给 PUBLIC / finance_ai_reader
DO $$
DECLARE
    role_name text;
    seq_name text := pg_get_serial_sequence('public.fact_expense_detail', '明细ID');
BEGIN
    FOREACH role_name IN ARRAY ARRAY['financeapp', 'finance_runtime']
    LOOP
        IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = role_name) THEN
            EXECUTE format(
                'GRANT SELECT, INSERT, UPDATE, DELETE, TRUNCATE ON TABLE public.dim_expense_mapping, public.fact_expense_detail TO %I',
                role_name);
            IF seq_name IS NOT NULL THEN
                EXECUTE format('GRANT USAGE, SELECT, UPDATE ON SEQUENCE %s TO %I', seq_name, role_name);
            END IF;
        END IF;
    END LOOP;

    FOREACH role_name IN ARRAY ARRAY['finance_backup_operator', 'finance_backup_admin']
    LOOP
        IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = role_name) THEN
            EXECUTE format(
                'GRANT SELECT ON TABLE public.dim_expense_mapping, public.fact_expense_detail TO %I',
                role_name);
        END IF;
    END LOOP;
END
$$;

COMMIT;

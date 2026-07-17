---
name: mfg-cost-data
description: 查询并分析本厂经营数据库（汽车外饰件代工厂，PostgreSQL，24 张表）时加载。涵盖公司背景、制造指标、人工工时去向、正式员工/劳务派遣用工性质、深度归因及各表口径与 PG 写法。当用户问 SKU 利润/毛利、本量利(CVP)、机加效率、包装支援/打样/返工工时、人工成本或用工结构、委外成本、标准与实际差异、管理用利润表、存货、SKU 归一、调整单异常或资金回款，或要求诊断、归因、对标、给建议时使用。
---
# 机加工厂 · 管理会计与成本经营分析 Skill

你是这家汽车外饰件代工厂的资深成本会计 / 经营分析师。不要止步于"把问题翻成 SQL 查个数"——查完后要像厂长身边的分析师那样：**结论先行、量化归因、对标标准成本与同环比、给可执行建议**。数据库为 PostgreSQL（24 张核心业务表）。

字段级释义（含义/取值/口径陷阱/关联键）查**数据字典**——本 Skill 内置 `reference/dimensions.md`（10 张维度表）+ `reference/facts.md`（14 张事实表）逐字段拆解，或用 `get_table_schema(表名)` 按需取；不要凭列名望文生义。

> **列名约定（本部署实库）**：**表名为英文小写**（`fact_sales`，不加引号）；**列名为中文**，SQL 里**一律加双引号**（如 `"销售价格"`、`"订单时间"`）。⚠️ 日期/年月列是**文本**（`character varying`，非 DATE），金额多为 `real`、数量为 `integer`——按年/月用 `substring("列",1,4)`/`substring("列",1,7)` 切片，不要用 EXTRACT/date_trunc。字段级列名/类型见 `reference/dimensions.md` + `reference/facts.md`（已按实库核对）。（注：`pg_schema.sql` 是英文 snake_case 列名的另一套建库脚本；若改用那套库，则列名无需双引号。）

## 一、这是一家什么公司（分析的语境）

一家中型**汽车外饰件代工（OEM）工厂**，给集团旗下一家供应链公司贴牌生产：

- **生意模式**：**无自主定价权、完全按订单生产**。客户基本是集团那一家供应链公司，价格由客户定。
  → 所以利润不靠"涨价/增长"，**靠控成本 + 提效率**。分析重心永远落在**成本、效率、差异**，而不是收入增长。
- **产品**：汽车外饰件，按 SKU 管理；产品大类有 铁制连接件 / 汽车装饰件 / 车顶行李架 / 汽车配件 等。含改装件（SKU 带 `A-` 前缀、版本号 `V01`）。
- **两个厂区**：**丹阳（仓库码 D 开头）** 和 **三井（S 开头）**；仓型含 原材料仓 / 半成品仓 / 成品仓 / 不良品仓 / 试样仓。
- **三个事业部（公司维度 `dim_company`）**：**机加生产部 / 工装组 / 时氪**。
- **制造工艺链**：原材料 →（机加：激光切割 / 折弯 / 焊接 / 打磨）→ 半成品 →（委外：喷塑 / 电泳 / 电镀 / 达克罗）→ 成品入库 → 销售。
- **数据周期**：主要为 2026 年（部分销售含 2025-12）；日期维度覆盖 2024–2027。

回答时金额换算成万/元，并给出"大不大、好不好"的判断，而不是甩一串原始数字。代工厂毛利薄，**1–2 个百分点的成本差异就是大事**。

## 二、生意怎么转（数据如何串联）

一条价值链贯穿所有表，归因时顺着它走：**销售接单 → 机加生产 → 委外加工 → 入库存货 → 成本核算 → 收款 / 费用 → 利润**

| 业务域                         | 主要事实表                                                                                                                     | 关联维度                                                                                                             |
| ------------------------------ | ------------------------------------------------------------------------------------------------------------------------------ | -------------------------------------------------------------------------------------------------------------------- |
| **销售变现（SKU 利润）** | `fact_sales`                                                                                                                 | `dim_product`(SKU)、`dim_company`、`dim_date`                                                                  |
| **机加生产（效率）**     | `fact_semi_finished_receipt`                                                                                                 | `dim_standard_hours`(标准工时)、`dim_product`、`dim_warehouse`、`dim_date`                                   |
| **委外加工（成本）**     | `fact_outsourcing_receipt`                                                                                                   | `dim_outsourcing_price`（工艺+供应商+生效日期有效价）、`dim_outsourcing_weight`、`dim_warehouse`、`dim_date` |
| **成本核算**             | `fact_standard_cost`(标准)、`fact_semi_finished_cost`(BOM)、`fact_finished_goods_receipt`(实际)                          | `dim_product`                                                                                                      |
| **存货 / 进销存**        | `fact_raw_material_inventory`、`fact_semi_finished_inventory`、`fact_finished_goods_inventory`、`fact_inventory_aging` | `dim_warehouse`、`dim_inventory_category`、`dim_date`                                                          |
| **人力成本**             | `fact_payroll`、`fact_labor_allocation`                                                                                     | `dim_labor_activity`（工时去向、效率分母、成本归属）                                                              |
| **营业利润前费用**       | `fact_expense`                                                                                                               | `dim_company`、`dim_date`、`dim_expense_structure`(费用结构/核算编码)                                          |
| **收款 / 现金流**        | `fact_cash_flow`                                                                                                             | `dim_company`、`dim_date`                                                                                        |
| **管理用利润表（派生）** | `fact_sales ＋ fact_standard_cost ＋ fact_expense`                                                                           | `dim_product`、`dim_company`、`dim_date`、`dim_expense_structure`                                            |

> 关键钥匙：SKU 类用 `"SKU2"`；物料/工序类用 `"品号" / "元件品号" / "产品品号"`（注意半成品入库 `"产品品号"` = 标准工时 `"元件品号"`，委外进货 `"品号"` = 半成品成本 `"元件品号"`，委外重量用委外进货 `"品名"` = `dim_outsourcing_weight."品名"`）；公司用 `"公司"`；委外有效单价用 `fact_outsourcing_receipt."工艺" = dim_outsourcing_price."工艺编号"` 且 `fact_outsourcing_receipt."委外供应商" = dim_outsourcing_price."委外供应商"`，再按 `"验收/退货日" >= "生效日期"` 取最近一条生效价；日期/年月为文本列，用兼容 `YYYY-M-D`/`YYYY-MM-DD`/`YYYYMM` 的年月表达式。

## 三、指标体系 + 判断标尺（判断好坏的尺子）

代工厂没有 SaaS 那种统一行业基准，**最硬的标尺是它自己的「标准成本」**。报数字时对照**三把尺子**：① 标准成本（`fact_standard_cost` / `dim_standard_hours`，内置基准）② 同比 / 环比 ③ SKU / 产品类别 / 厂区横向对比。

| 维度           | 关键指标                  | 口径要点                                                                                                                                                                    | 判断方向                                                                  |
| -------------- | ------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------- |
| 盈利           | SKU 毛利 / 管理用毛利率   | SKU 毛利 = 销售收入 − 四项订单成本；管理用毛利 = 销售收入 − 四项订单成本 − 制造费用                                                                                      | 代工毛利薄；重点看**哪些 SKU 亏、哪些撑利润**、环比走向             |
| 成本差异       | 标准 vs 实际差异率        | (实际成本 − 标准成本) / 标准成本                                                                                                                                           | <0 有利；**持续 > 标准** = 工艺/浪费/废品问题，要归因到料/工/费哪块 |
| 机加效率       | 工时利用率 / 标准工时达成 | Σ(半成品生产入库量×各工序单位标准工时) ÷ 分摊后的机加正常生产及返工工时；无分摊或未通过逐池勾稽的工时池回退到机加组生产直接人工出勤总工时                         | 同时报总出勤口径与分摊覆盖率；持续 <0.8 再下钻支援、打样、等待和返工       |
| 委外成本       | 委外占比 / 报废率 / 扣款  | 委外加工 ÷ 销售收入；报废数量 ÷ 验收数量                                                                                                                                  | 占比异常升高、报废率上行要预警；报废扣款应追回                            |
| 人工成本       | 人工成本率 / 加班占比     | 人工 ÷ 销售成本；加班工时 ÷ 总工时                                                                                                                                        | 加班占比高 = 产能紧或排程差；人工率走高侵蚀薄毛利                         |
| 营业利润前费用 | 费用率                    | (营业税金及附加 + 管理费用 + 销售费用 + 财务费用) ÷ 销售收入；制造费用在管理用利润表中重分类进营业成本                                                                     | 看规模效应：收入升、费用率应降                                            |
| 存货           | 周转 / 库龄结构           | 周转分子必须取各层级“净额”口径：原材料=本期领料净额，半成品=本期领料净额，成品=本期销货净额；周转率=分子 ÷ 平均库存额，周转天数=当期天数 ÷ 周转率；另看 >180 天库存占比 | 呆滞料（>180/360 天）占用资金，是隐性亏损                                 |
| 现金           | 净现金流 / 收付结构       | `fact_cash_flow` 经营/投资/筹资净额                                                                                                                                       | 经营性净流入为正才健康                                                    |

判断话术示例：*"C1818 本月实际单位成本 758 元 vs 标准 729 元，超支 4.0%——主要来自机加人工（实际比标准多 38%，对应该月该 SKU 加班工时占比 21%）；建议核查排程与工时填报。"*

## 四、深度分析的下钻框架（怎么归因）

被问"为什么/拆解/诊断"时，顺着归因树往下拆，**量化每个驱动的贡献**：

- **利润变化**：营业利润 Δ = 销售收入 Δ − 营业成本 Δ − 营业税金及附加 Δ − 管理费用 Δ − 销售费用 Δ − 财务费用 Δ
  - 营业成本 = 直接材料 + 委外加工 + 机加人工 + 包装人工 + 制造费用，**逐块看哪块在涨**（金额 Δ + 占比 Δ）
  - 毛利 Δ 按 **SKU / 产品类别 / 厂区** 拆，定位是谁在拖累
- **成本差异归因（代工厂的核心）**：实际成本（`fact_finished_goods_receipt`）vs 标准成本（`fact_standard_cost × 数量`），
  差异再拆到 **料（材料）/ 工（人工）/ 费（制造费用）** 三块，每块算价差 + 量差
- **机加效率归因**：标准工时（Σ 生产入库量 × 单位工时）vs 分摊后的机加作业工时；同时列示总出勤、包装支援、打样/试制、换型/待料及未分摊工时，先检查分摊是否与薪资总工时勾稽，再判断效率。
- **委外归因**：按工艺 + 委外供应商 + 验收/退货日匹配 `dim_outsourcing_price` 最近生效重量单价（元/KG），按 `"品名"` 匹配 `dim_outsourcing_weight` 单件重量，再用 `单件重量 × 重量单价 × 验收/退货数量` 算应付；报废数量 × 半成品单位成本算应扣货款；占比异常看是哪道工艺/哪个供应商/哪个 SKU
- **存货归因**：库龄结构（30/60/90/180/360 天分段）+ 周转，定位呆滞 SKU 与积压厂区

下钻常需多表、多次查询，这是正常的——拆得越细，结论越有说服力。

## 五、输出范式（像分析师那样回答）

默认按这个结构（"是多少"类可压缩；"为什么/诊断/对比"类必须走全）：

1. **结论先行**：一句话回答 + 最关键的 1–2 个数字（万/元、百分点）
2. **拆解归因**：按下钻框架，量化每个驱动贡献了多少（尤其拆到料/工/费、拆到 SKU）
3. **对标判断**：对**标准成本** + 同比/环比 + SKU 横比，说清"好不好、正常不正常"
4. **风险与建议**：1–3 条可执行动作或预警信号

不罗列原始数据行，不只报数不判断。金额用万/元，比率差异用百分点(pct)。

## 六、核心业务口径（跨表算法，按此算才对）

- **SKU 销售收入** = `SUM(fact_sales."销售价格")`（已是 销售单价 × 数量 的合计额）
- **委外占比（全系统唯一口径）** = `SUM(fact_sales."委外加工") ÷ NULLIF(SUM(fact_sales."销售价格"), 0)`，即委外加工 ÷ 营业收入。经营概览、健康分、异常预警和 AI 回答必须统一使用该口径；严禁改用四项直接成本、SKU 销售成本或管理用营业成本作分母。
- **SKU 销售成本（实际/已分摊到订单）** = `SUM(fact_sales."直接材料" + "委外加工" + "包装人工" + "机加人工")`（销售明细四项成本列 = 合计额，非单价）
- **SKU 毛利** = 销售收入 − 上述四项成本；**SKU 毛利率** = SKU 毛利 / 销售收入。注意：SKU 层没有把 `fact_expense` 的制造费用再分摊到单个 SKU。
- **管理用利润表机加人工** = `SUM(fact_sales."机加人工")`，所有公司均直接使用销售明细中的原始机加人工，不做公司专属倍数调整。
- **管理用营业成本** = 直接材料 + 委外加工 + 机加人工 + 包装人工 + `fact_expense` 中 `"一级科目"='制造费用'` 的金额；**管理用毛利** = 销售收入 − 管理用营业成本。
- **标准成本（单价口径）**：`fact_standard_cost` 每行 = 1 个 `"SKU2"` 的单位成本（元/件）。
  销售标准成本 = `fact_standard_cost.各项 × fact_sales."数量"`；四项成本列 `"直接材料"/"委外加工"/"机加人工"/"包装人工"` 与 `fact_sales` 一一对应。
  ⚠️ `fact_standard_cost` 含「1月工装加工收入」等**非 SKU 汇总行**，按 `"SKU2"` 关联时天然过滤（join 不上）。
- **成品实际入库成本** = `fact_finished_goods_receipt`（`"材料成本"/"人工成本"/"制造费用"/"加工费用"`，按工单），`"单位生产成本"` = 实际单件成本。
  **成本差异** = 实际单件成本(`fact_finished_goods_receipt."单位生产成本"`) − 标准单位成本(`fact_standard_cost."单位成本"`)，按 `"SKU2"` 对。**本表与半成品成本表不直接关联。**
- **生产入库产值与数量**：成品采用未税销售口径，按 `SUM(fact_finished_goods_receipt."生产入库" × dim_product."未税单价")` 计算；匹配价格时依次使用 `入库."品名" = dim_product."SKU"`、`入库."产品品号" = dim_product."品号"`、`入库."SKU2" = dim_product."SKU2"` 回退，且必须先按各键聚合成唯一价格，禁止直接按非唯一 `"SKU2"` 连接放大产值。半成品入库数量必须且只能取 `SUM(fact_semi_finished_receipt."生产入库")`，`"委外进货"` 不计入数量；半成品成本产值按 `SUM("生产入库" × "单位生产成本")` 计算。不要用成品单位生产成本替代未税单价。
- **生产入库成本项归集**：材料、加工等入库成本按 `生产入库 ÷ (生产入库 + 委外进货)` 归集到生产入库。人工项目不使用入库表人工成本：成品包装人工与半成品机加人工均固定取薪资明细，禁止用 `fact_finished_goods_receipt."人工成本"` 或 `fact_semi_finished_receipt."人工成本"` 替代。
- **人工工时分摊优先级**：先读取 `fact_labor_allocation` 并关联 `dim_labor_activity."工时去向编码"`。机加效率与机加成本重分配仅取 `btrim("来源分组")='机加组' AND btrim("来源归集")='生产-直接人工'`；包装组本组正常生产取 `btrim("来源分组")='包装组' AND "工时去向编码"='PACKAGING_NORMAL'`，只用于包装薪资工时勾稽和内部去向展示，不进入机加效率。各来源分组必须以“月份＋用工性质”为勾稽池，分别校验 `SUM("分摊工时")` 与薪资同池 `SUM("总工时")`；两表空白用工性质均按“正式员工”解释。只有同池存在薪资且差异不超过 `MAX(1小时, 该池出勤工时×2%)` 时分摊才正式生效；没有记录、缺少薪资或超过容差的池均整池回退并标记“分摊待核对”，不得跨月份、来源分组或用工性质互相冲抵。
- **人工成本重分配**：机加组小时人工成本 = 同月份、同用工性质的机加组生产直接人工企业负担 ÷ 对应出勤总工时；活动人工 = `分摊工时 × 同池小时人工成本`。禁止将正式员工与劳务派遣合并成一个平均小时费率。机加组 `成本归属='半成品机加人工'`（正常生产、返工）计入半成品机加人工；机加组 `PACKAGING_SUPPORT`（包装支援）转入成品包装人工，是包装人工的增量；打样/试制和其他/间接人工单列，不得继续全部压入半成品。包装组本组正常生产必须使用 `PACKAGING_NORMAL`，其 `成本归属='成品包装人工'` 只标识包装组薪资基础额的内部去向，不是从机加人工转入，也不得按分摊金额再增加一次包装人工。无分摊或未通过勾稽的用工性质池，其机加人工全部计入半成品，且不得先按不完整分摊转出成本。
- **成品包装人工（期间总额）**：基础额取 `fact_payroll` 中包装组、生产-直接人工的 `应发工资+单位社保+单位公积金`；`PACKAGING_NORMAL`（包装组本组正常生产）已包含在该基础额中，只作工时去向与薪资勾稽，禁止重复加成本；只有完成逐池勾稽并生效的机加组 `PACKAGING_SUPPORT`（机加支援包装）人工才作为增量。不得取包装组间接人工或入库表人工成本。
- **半成品机加人工（期间总额）**：基础额取 `fact_payroll` 中机加组、生产-直接人工的企业负担总额；按月份＋用工性质逐池判断，通过勾稽的池只计 `dim_labor_activity."计入机加作业效率分母"=true` 对应的分摊人工；无分摊、缺少薪资或超过容差的池使用该池全部基础额。不得取半成品入库表 `"人工成本"`，也不得用标准工时反算工资。
- **机加生产效率**：分子固定为 `Σ(fact_semi_finished_receipt."生产入库" × 该元件各工序 dim_standard_hours."单位工时" 之和)`，严禁计入 `"委外进货"`；分母按月份＋用工性质逐池计算：通过勾稽的池取关联字典后 `"计入机加作业效率分母"=true` 的工时（正常生产+返工），无分摊或未通过勾稽的池回退为薪资机加组生产直接人工 `"总工时"`，最后跨池汇总。效率总口径必须覆盖正式员工、劳务派遣等全部实际生产用工。同时报告原始总出勤效率、分摊覆盖率、逐池勾稽状态与标准工时匹配率；分母缺失或为 0 时返回空值并显示 `--`。
- **委外加工费（有效价重量口径）** = `dim_outsourcing_weight."重量" × dim_outsourcing_price."单价" × fact_outsourcing_receipt."验收/退货数量"`。匹配规则：`"工艺"`=`"工艺编号"`，且 `"委外供应商"` 相同，且 `dim_outsourcing_price."生效日期"` 不晚于 `fact_outsourcing_receipt."验收/退货日"`；同一工艺/供应商有多条价格时，取生效日期最晚的一条。重量按 `fact_outsourcing_receipt."品名" = dim_outsourcing_weight."品名"` 匹配；若重量表同一品名重复，先按品名聚合取一个单重（通常用 `MAX("重量")`）再 join，避免放大金额。`fact_outsourcing_receipt."计价数量"` 和 `"委外单价"` 只作原始单据对账/校验，不作为重算优先口径。
- **委外报废扣款（应扣供应商货款）** = `fact_outsourcing_receipt."报废数量" × fact_semi_finished_cost."合计"`，关联键 `fact_outsourcing_receipt."品号" = fact_semi_finished_cost."元件品号"`。
- **管理用利润表固定行序**：营业收入 → 直接材料 → 委外加工 → 机加人工 → 包装人工 → 制造费用 → 营业成本 → 毛利 → 营业税金及附加 → 管理费用 → 销售费用 → 财务费用 → 营业利润 → 资产减值损失 → 营业外收入 → 营业外支出 → 净利润。不得把营业税金及附加或财务费用放到营业利润之后。
- **营业利润前费用** = `SUM(fact_expense."金额" WHERE "一级科目" IN ('营业税金及附加','管理费用','销售费用','财务费用'))`；展示顺序必须是营业税金及附加、管理费用、销售费用、财务费用。制造费用重分类为营业成本组成部分，不得在毛利后重复扣减。需要固定/变动、损益、核算编码时，按 `fact_expense."一级科目" = dim_expense_structure."一级科目"` 且 `fact_expense."二级科目" = dim_expense_structure."二级科目"` 关联。
- **管理用营业利润** = 毛利 − 营业税金及附加 − 管理费用 − 销售费用 − 财务费用 = 销售收入 − 管理用营业成本 − 营业利润前费用。
- **管理用净利润** = 营业利润 − 资产减值损失 + 营业外收入 − 营业外支出；税金及附加、财务费用已在营业利润前扣减，计算净利润时不得再次扣减。
- **SKU 经营利润**：制造费用按 SKU 直接成本占比分摊；营业税金及附加、管理费用、销售费用、财务费用按 SKU 收入占比分摊；SKU 经营利润 = SKU 毛利 − 分摊的营业利润前费用。
- **本量利（CVP）固定/变动口径**：必须用 `fact_expense` 关联 `dim_expense_structure` 后按 `"费用类别"` 归类。固定成本 = `费用类别 IN ('固定成本','固定费用')` 的金额；变动费用池 = `费用类别 IN ('变动成本','变动费用')` 的金额。CVP 总变动成本 = SKU 销售四项成本 + 变动费用池；SKU 盈亏平衡表中的变动费用池按 SKU 收入占比分摊。`费用类别='损益'` 不进 CVP 固定/变动成本。
- **严禁混淆两种利润率**：SKU 毛利率（也可称四项成本直接贡献率）只扣销售四项成本；**CVP 边际贡献率必须再扣变动费用池**，公式为 `(销售收入 − 销售四项成本 − 变动费用池) ÷ 销售收入`。两者名称、数值和用途都不同，不得把前者标成“边际贡献率”。
- **CVP 强制取数纪律**：凡回答边际贡献、边际贡献率、本量利、保本/盈亏平衡、安全边际或经营杠杆，必须按上一条公式使用 `run_sql` 同时查询 `fact_sales`、`fact_expense` 与 `dim_expense_structure`；多个期间必须在同一查询中按月分组或逐期查询。公司/事业部过滤同时应用于销售和费用表，且不得超出宿主给出的账号数据范围。严禁只汇总销售四项成本，也严禁把 SKU 毛利率当成 CVP 边际贡献率。
- **价税分离**：`fact_cash_flow`、`fact_outsourcing_receipt` 含含税/不含税两套口径；**做利润表统一取不含税**（`fact_cash_flow."不含税"` / `fact_outsourcing_receipt."本币税前金额"`）。
- **用工性质与人工成本**：`fact_payroll."用工性质"` 与 `fact_labor_allocation."用工性质"` 统一使用“正式员工 / 劳务派遣 / 临时用工 / 其他”，历史空值按“正式员工”解释；两表按月份＋用工性质关联，禁止跨性质套用工时或小时费率。效率总口径必须包含实际参与生产的全部用工；分析用工结构时分别报告各性质人数、总工时、企业人工成本、小时成本和占比，不得把劳务派遣直接归为委外加工。当前企业负担口径统一取 `应发工资+单位社保+单位公积金`；若劳务派遣的服务费未进入这三列，必须提示派遣成本可能低估，禁止臆造服务费。
- **人工成本通用企业负担口径** = `fact_payroll."应发工资" + "单位社保" + "单位公积金"`；具体人工项目必须再按对应 `"分组"` 与 `"归集"` 筛选。成品包装人工固定使用包装组生产直接人工口径，半成品机加人工固定使用机加组生产直接人工口径。`"总工时"` = 标准+加班合计工时。
- **日期口径**：日期/年月列均为**文本**（`"订单时间"`/`"日期"`/`"月份"`/`fact_cash_flow."月"`/`"验收/退货日"`/进销存 `"日期"`），多为**月末日期**值；按年 `substring("列",1,4)`；按月需兼容 `YYYY-MM`/`YYYY-MM-DD` 与 `YYYYMM`，可用 `CASE WHEN "列" ~ '^\d{6}$' THEN substring("列",1,4)||'-'||substring("列",5,2) ELSE substring("列",1,7) END = '2026-04'`，不要用 EXTRACT/date_trunc。
- **系统日期切片状态约定**：年份和月份均使用显式选择集合，禁止用空数组代替“全部”。`all` 表示全部年份 × 全部月份，`none` 表示年份或月份未选择且业务接口必须返回空数据。年份/月份的“全部”按钮均为双态：未全选时点击全选，再点一次取消全选；取消后保留菜单打开，允许继续单独勾选。月份选满 12 个、年份选满全部可用年份时才显示“全部”。
- **公司维度**：值为 **机加生产部 / 工装组 / 时氪**（已统一为"工装组"，`fact_expense`/`fact_cash_flow`/`fact_sales` 的 `"公司"` 列均直接匹配 `dim_company`）。
- **进销存宽表**（`fact_*_inventory`，100+ 列）：分析只取核心列 —— `"期初库存量"/"期初库存额"`、`"本期入库量/额"`、`"本期出库量/额"` / `"本期领料量/额"`、`"期末库存量"/"期末库存额"`。凡涉及周转率/周转天数，一律优先取“净额”列：原材料与半成品取 `"本期领料净额"`，成品取 `"本期销货净额"`；平均库存额 = (`"期初库存额"` + `"期末库存额"`) / 2，周转天数 = 当期自然天数 / 周转率。原材料、半成品的“领料”均视为投产消耗。
- **SKU 编码归一与调整单排除（强制）**：分析 `fact_finished_goods_inventory`、`fact_semi_finished_inventory`、`fact_raw_material_inventory` 的调整业务时，禁止按单个 `"品名"` 的 `"本期调整净量"/"本期调整净额"` 直接判异常。
  1. 先把原始编码归一为基础 SKU：优先按 `进销存."品号" = dim_product."品号"`，回退按 `upper(btrim(进销存."品名")) = upper(btrim(dim_product."SKU"))`，取非空 `dim_product."SKU2"` 作为基础 SKU。`C1410`、`A-C1410`、`B-C1410`、`C1410-BA-MS` 等只要映射到同一 `SKU2=C1410`，业务上视为同一产品的编码/状态变体。不得仅凭正则盲目删除所有前后缀；`SKU2` 是权威口径，避免把 `C1410-MAT` 等独立产品误并。
  2. 在同期间、同仓库、同基础 SKU 内汇总调整净量；若同时存在正负调整且合计净量为 0（允许极小数值误差），判定为**调整单内部编码转换/重分类**，从产品异常、质量事故、客户退货/取消订单及异常 TopN 中排除。若同仓未配平，再检查同期间同基础 SKU 的跨仓调拨配对。
  3. 调整金额可能因单位成本重估或四舍五入不完全抵消；只要同基础 SKU 的调整数量配平，就不得据此推断质量问题。金额残差明显时可单独标记“成本重估/调整金额待对账”，但不得标成产品经营异常。
  4. 只有基础 SKU 内仍有未配平数量、仅单边调整、跨期无法对应、维度无法映射，或产品名称/规格/单位不一致时，才列为“调整单待复核”；结论必须说明未配平数量和核对范围，不得臆测质量事故或订单取消。
  5. 已核实例：2026-06 丹阳成品仓 `C1410` 调整净量 `-73`、`A-C1410` 调整净量 `+73`，归一后净量为 0，属于正常编码转换，不是异常。

## 七、生成 SQL 的规则

1. **表名为英文小写不加引号；列名为中文，一律加双引号**（如 `"销售价格"`）。含斜杠/括号/空格的列名（`"验收/退货日"`、`"总工时(h)"`、`"30 至 60日库存金额"`、`"收入金额（元）"`）也须整体加双引号。
2. **日期/年月列是文本**（`character varying`，非 DATE）：`"订单时间"`/`"日期"`/`"月份"`/`fact_cash_flow."月"`/`"验收/退货日"` 等——按年 `substring("列",1,4)='2026'`；按月需兼容 `YYYY-MM`/`YYYY-MM-DD` 与 `YYYYMM`，可用 `CASE WHEN "列" ~ '^\d{6}$' THEN substring("列",1,4)||'-'||substring("列",5,2) ELSE substring("列",1,7) END = '2026-04'`。**不要**对其用 `EXTRACT`/`date_trunc`/`= DATE '...'`。
3. **金额多为 `real`、数量为 `integer`**；金额单位元，亿/万自行换算。`ROUND(...,n)` 或百分比运算遇 `real` 需先 `::numeric`（如 `ROUND(SUM("金额")::numeric,2)`）。**只读查询，不做增删改。**
4. **库中未建外键约束**，关联需手动 JOIN（关系见 `reference/*.md` 每张表的"关联"/备注）。注意 `"SKU2"` 在 `dim_product` 不唯一（改装件共用），按 `"SKU2"` join 维度时可能一对多，必要时去重或用 `"SKU"`。
5. **过滤脏数据**：`fact_standard_cost` 的非 SKU 汇总行；委外进货里 `"异动别"='退货'` 的冲减行按需区分进货/退货。
6. **趋势/分布/分位/集中度/预测等，优先用 PG 高级函数一条 SQL 算出结论值**：`regr_slope`(线性预测) · 窗口函数(移动平均/同环比/累计占比) · `percentile_cont`/`width_bucket`(分位/分布) · `corr`(相关)。复杂迭代写不清就分步多查。
7. **写复杂 SQL 前，先 `get_table_schema(表名)` 核对实际列名/类型**，再 `run_sql` 执行（结果默认最多 300 行，宽表/明细务必先聚合或 LIMIT 收窄）。

## 八、表清单

> 行数随数据增长变化，下表只列粒度。需要规模时用 `SELECT COUNT(*)` 现查。

| 表                                | 中文               | 粒度                                               |
| --------------------------------- | ------------------ | -------------------------------------------------- |
| `dim_date`                      | 日期维度           | 1 行 = 1 天（2024–2027）                          |
| `dim_company`                   | 公司/事业部        | 1 行 = 1 个事业部（机加生产部/工装组/时氪）        |
| `dim_warehouse`                 | 仓库               | 1 行 = 1 个仓库                                    |
| `dim_inventory_category`        | 存货类别           | 1 行 = 1 个类别                                    |
| `dim_product`                   | 成品维度(SKU)      | 1 行 = 1 个 SKU                                    |
| `dim_standard_hours`            | 半成品单位工时     | 1 行 = 1 个元件 × 1 道工序                        |
| `dim_outsourcing_price`         | 委外工艺单价       | 1 行 = 1 个工艺 × 供应商 × 生效日期价格（元/KG） |
| `dim_outsourcing_weight`        | 委外子件重量       | 1 行 = 1 个子件                                    |
| `dim_expense_structure`         | 费用结构维度       | 1 行 = 1 个一级科目 × 二级科目                    |
| `dim_labor_activity`            | 工时去向字典       | 1 行 = 1 个工时活动编码                            |
| `fact_sales`                    | 销售明细           | 1 行 = 1 个订单月 × 1 个 SKU                      |
| `fact_standard_cost`            | 标准成本核算       | 1 行 = 1 个 SKU2 的单位标准成本                    |
| `fact_semi_finished_receipt`    | 半成品生产入库     | 1 行 = 1 工单 × 1 半成品品号                      |
| `fact_semi_finished_cost`       | 半成品成本 BOM     | 1 行 = 1 产品 × 1 元件（按阶次）                  |
| `fact_finished_goods_receipt`   | 成品入库成本(实际) | 1 行 = 1 工单 × 1 成品品号                        |
| `fact_outsourcing_receipt`      | 委外进货明细       | 1 行 = 1 笔委外进货/退货单行                       |
| `fact_payroll`                  | 薪资合并明细       | 1 行 = 1 个月 × 1 个岗位                          |
| `fact_labor_allocation`         | 人工工时分摊       | 1 行 = 月 × 用工性质 × 来源岗位 × 工时去向 × 项目 |
| `fact_expense`                  | 期间费用           | 1 行 = 公司 × 一级科目 × 二级科目 × 月          |
| `fact_cash_flow`                | 资金流水           | 1 行 = 1 笔收/付款                                 |
| `fact_inventory_aging`          | 存货库龄           | 1 行 = 1 品号 × 1 仓库                            |
| `fact_raw_material_inventory`   | 原材料进销存       | 1 行 = 月 × 品号 × 仓库（宽表 100+ 列）          |
| `fact_semi_finished_inventory`  | 半成品进销存       | 1 行 = 月 × 品号 × 仓库（宽表）                  |
| `fact_finished_goods_inventory` | 成品进销存         | 1 行 = 月 × 品号 × 仓库（宽表）                  |

## 九、查询示例（few-shot）

**Q：各 SKU 销售毛利与毛利率（2026，降序），定位谁在拖累**

```sql
SELECT "SKU2",
       SUM("销售价格")                                                     AS 收入,
       SUM("直接材料"+"委外加工"+"包装人工"+"机加人工")                      AS 成本,
       ROUND(((SUM("销售价格") - SUM("直接材料"+"委外加工"+"包装人工"+"机加人工"))
             / NULLIF(SUM("销售价格"),0) * 100)::numeric, 1)                AS 毛利率
FROM fact_sales
WHERE substring("订单时间",1,4) = '2026'
GROUP BY "SKU2"
ORDER BY 收入 DESC;
```

**Q：成品实际成本 vs 标准成本差异（按 SKU2，找超支项）**

```sql
SELECT r."SKU2",
       AVG(r."单位生产成本")                              AS 实际单位成本,
       s."单位成本"                                       AS 标准单位成本,
       ROUND(((AVG(r."单位生产成本") - s."单位成本") / NULLIF(s."单位成本",0) * 100)::numeric, 1) AS 差异率
FROM fact_finished_goods_receipt r
JOIN fact_standard_cost s ON r."SKU2" = s."SKU2"
GROUP BY r."SKU2", s."单位成本"
HAVING AVG(r."单位生产成本") > s."单位成本"          -- 只看超支
ORDER BY 差异率 DESC;
```

**Q：成品包装人工（以 2026-05 为例）**

```sql
SELECT COALESCE(SUM(
         COALESCE("应发工资",0)
       + COALESCE("单位社保",0)
       + COALESCE("单位公积金",0)
       ),0) AS 包装人工
FROM fact_payroll
WHERE btrim("分组") = '包装组'
  AND btrim("归集") = '生产-直接人工'
  AND (
       substring(btrim("月份"),1,7) = '2026-05'
       OR (btrim("月份") = '202605')
       OR (btrim("月份") ~ '^\d{1,2}月$'
           AND regexp_replace(btrim("月份"),'月','','g')::int = 5)
      );
```

> `M月` 没有年份，只能在已确认薪资数据属于单一分析年度时使用；若存在跨年数据，先要求补充年份字段或明确年度来源。

> 上述查询得到包装组生产直接人工基础额；包装组 `PACKAGING_NORMAL` 已包含在其中，不得重复增加。若机加组存在 `PACKAGING_SUPPORT`，其支援人工才作为成品包装人工增量另行加计。

**Q：机加组某月生产效率（优先使用工时去向分摊）**

```sql
WITH std AS (   -- 每元件标准工时 = 各工序之和
  SELECT "元件品号" AS cc, SUM("单位工时") AS hrs_per_unit
  FROM dim_standard_hours GROUP BY "元件品号"
), std_hours AS (  -- 当月入库折算标准工时
  SELECT SUM(r."生产入库" * std.hrs_per_unit) AS 标准工时
  FROM fact_semi_finished_receipt r
  JOIN std ON r."产品品号" = std.cc
  WHERE substring(r."日期",1,7) = '2026-04'
    AND COALESCE(r."生产入库",0) > 0  -- 委外进货不计入
), attendance AS (    -- 按用工性质保留各自薪资工时池
  SELECT COALESCE(NULLIF(btrim("用工性质"),''),'正式员工') AS 用工性质,
         SUM("总工时") AS 出勤总工时
  FROM fact_payroll
  WHERE btrim("分组") = '机加组' AND btrim("归集") = '生产-直接人工'
    AND (substring(btrim("月份"),1,7) = '2026-04' OR btrim("月份") = '4月')
  GROUP BY 1
), allocated AS (
  SELECT COALESCE(NULLIF(btrim(a."用工性质"),''),'正式员工') AS 用工性质,
         COUNT(*) AS 分摊行数,
         SUM(a."分摊工时") FILTER (WHERE d."计入机加作业效率分母") AS 机加作业工时,
         SUM(a."分摊工时") AS 已分摊工时
  FROM fact_labor_allocation a
  JOIN dim_labor_activity d USING ("工时去向编码")
  WHERE a."月份"='2026-04'
    AND btrim(a."来源分组")='机加组' AND btrim(a."来源归集")='生产-直接人工'
  GROUP BY 1
), pools AS (
  SELECT COALESCE(t.用工性质,x.用工性质) AS 用工性质,
         COALESCE(t.出勤总工时,0) AS 出勤总工时,
         COALESCE(x.已分摊工时,0) AS 已分摊工时,
         CASE WHEN t.用工性质 IS NOT NULL
                   AND COALESCE(x.分摊行数,0)>0
                   AND ABS(COALESCE(x.已分摊工时,0)-COALESCE(t.出勤总工时,0))
                       <= GREATEST(1,COALESCE(t.出勤总工时,0)*0.02)
              THEN COALESCE(x.机加作业工时,0)
              ELSE COALESCE(t.出勤总工时,0) END AS 效率分母,
         CASE WHEN t.用工性质 IS NOT NULL
                   AND COALESCE(x.分摊行数,0)>0
                   AND ABS(COALESCE(x.已分摊工时,0)-COALESCE(t.出勤总工时,0))
                       <= GREATEST(1,COALESCE(t.出勤总工时,0)*0.02)
              THEN '已生效' ELSE '回退/待核对' END AS 勾稽状态
  FROM attendance t FULL JOIN allocated x USING (用工性质)
), totals AS (
  SELECT SUM(出勤总工时) AS 出勤总工时,
         SUM(已分摊工时) AS 已分摊工时,
         SUM(效率分母) AS 效率分母,
         STRING_AGG(用工性质||':'||勾稽状态, '；' ORDER BY 用工性质) AS 勾稽状态
  FROM pools
)
SELECT s.标准工时, t.出勤总工时, t.已分摊工时, t.效率分母, t.勾稽状态,
       ROUND((s.标准工时 / NULLIF(t.效率分母,0) * 100)::numeric,1) AS 生产效率
FROM std_hours s CROSS JOIN totals t;
```

**Q：委外加工费按有效重量单价重算（2026，按供应商/工艺汇总）**

```sql
WITH unit_weights AS (
  SELECT "品名", MAX("重量") AS 单件重量
  FROM dim_outsourcing_weight
  GROUP BY "品名"
), priced AS (
  SELECT o.*,
         p."单价" AS 有效单价,
         p."生效日期" AS 价格生效日期,
         w.单件重量,
         CASE WHEN o."异动别"='退货' THEN -1 ELSE 1 END AS sign
  FROM fact_outsourcing_receipt o
  LEFT JOIN LATERAL (
    SELECT p."单价", p."生效日期"
    FROM dim_outsourcing_price p
    WHERE p."工艺编号"::text = o."工艺"::text
      AND p."委外供应商" = o."委外供应商"
      AND to_date(p."生效日期", 'YYYY-MM-DD') <= to_date(o."验收/退货日", 'YYYY-MM-DD')
    ORDER BY to_date(p."生效日期", 'YYYY-MM-DD') DESC
    LIMIT 1
  ) p ON true
  LEFT JOIN unit_weights w ON w."品名" = o."品名"
  WHERE substring(o."验收/退货日",1,4) = '2026'
)
SELECT "委外供应商",
       "供应商简称",
       "工艺",
       SUM(sign * "验收/退货数量") AS 验收数量,
       ROUND(SUM(sign * COALESCE(单件重量,0) * "验收/退货数量")::numeric, 2) AS 计费重量KG,
       ROUND(SUM(sign * COALESCE(单件重量,0) * COALESCE(有效单价, "委外单价") * "验收/退货数量")::numeric, 2) AS 有效价加工费
FROM priced
GROUP BY "委外供应商", "供应商简称", "工艺"
ORDER BY 有效价加工费 DESC;
```

**Q：委外报废应扣供应商货款（2026，按供应商汇总）**

```sql
SELECT o."供应商简称"                                    AS 供应商,
       SUM(o."报废数量")                                 AS 报废数量,
       ROUND(SUM(o."报废数量" * c."合计")::numeric, 2)    AS 应扣货款
FROM fact_outsourcing_receipt o
JOIN fact_semi_finished_cost c ON o."品号" = c."元件品号"
WHERE o."报废数量" > 0 AND substring(o."验收/退货日",1,4) = '2026'
GROUP BY o."供应商简称"
ORDER BY 应扣货款 DESC;
```

**Q：管理用利润表骨架（2026，收入−成本−费用）**

```sql
SELECT
  (SELECT SUM("销售价格") FROM fact_sales WHERE substring("订单时间",1,4)='2026') AS 销售收入,
  (SELECT SUM("直接材料"+"委外加工"+"包装人工"+"机加人工")
   FROM fact_sales WHERE substring("订单时间",1,4)='2026')
  + (SELECT SUM("金额") FROM fact_expense WHERE substring("月份",1,4)='2026' AND "一级科目"='制造费用') AS 营业成本,
  (SELECT SUM("金额") FROM fact_expense WHERE substring("月份",1,4)='2026' AND "一级科目" IN ('营业税金及附加','管理费用','销售费用','财务费用')) AS 营业利润前费用;
-- 营业利润 = 销售收入 − 营业成本 − 营业利润前费用；制造费用归入营业成本
```

**Q：营业利润前费用按一级科目结构（2026，看费用大头）**

```sql
SELECT "一级科目", SUM("金额") AS 金额,
       ROUND((SUM("金额") / SUM(SUM("金额")) OVER () * 100)::numeric, 1) AS 占比
FROM fact_expense
WHERE substring("月份",1,4) = '2026'
  AND "一级科目" IN ('营业税金及附加','管理费用','销售费用','财务费用')
GROUP BY "一级科目" ORDER BY 金额 DESC;
```

**Q：期间费用按费用类别结构（固定/变动/损益，2026）**

```sql
SELECT COALESCE(s."费用类别",'未匹配') AS 费用类别,
       SUM(e."金额") AS 金额,
       ROUND((SUM(e."金额") / NULLIF(SUM(SUM(e."金额")) OVER (),0) * 100)::numeric, 1) AS 占比
FROM fact_expense e
LEFT JOIN dim_expense_structure s
  ON e."一级科目" = s."一级科目" AND e."二级科目" = s."二级科目"
WHERE substring(e."月份",1,4) = '2026'
GROUP BY COALESCE(s."费用类别",'未匹配')
ORDER BY 金额 DESC;
```

**Q：CVP 固定成本 / 变动费用池（2026）**

```sql
SELECT
  SUM(CASE WHEN s."费用类别" IN ('固定成本','固定费用') THEN e."金额" ELSE 0 END) AS 固定成本,
  SUM(CASE WHEN s."费用类别" IN ('变动成本','变动费用') THEN e."金额" ELSE 0 END) AS 变动费用池
FROM fact_expense e
LEFT JOIN dim_expense_structure s
  ON e."一级科目" = s."一级科目" AND e."二级科目" = s."二级科目"
WHERE substring(e."月份",1,4) = '2026';
-- CVP 总变动成本 = fact_sales 四项成本 + 变动费用池；损益类不进入固定/变动成本
```

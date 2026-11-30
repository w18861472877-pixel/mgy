# 财务经营分析系统

> 安全基线（2026-07-28）：已启用 HttpOnly/SameSite 会话 Cookie、CSRF、服务端模块与 `data_scope` 鉴权、AI 会话与报告隔离、分钟级限流、用量审计、专用 AI 只读数据库角色和运行账号最小权限检查。内部部署不设置 AI 每日费用上限，仍受模型供应商账户额度约束。模型 API Key 使用受保护密钥环静态加密；部署到 HTTPS 环境时必须设置 `Security:Cookies:Secure=true`。

汽车外饰件代工厂经营分析系统。当前版本 **v0.9.13**，20 个功能模块已接入真实 PostgreSQL 数据。

## 技术栈
- 前端：Vue 3 + Vite + ECharts（`frontend/`，端口 5173）
- 后端：ASP.NET Core (.NET 10) + Npgsql + Dapper（`backend/`，端口 5080）
- 数据库：PostgreSQL（`localhost:5433` / 库 `postgres`），采购迁移应用后为 47 张公共数据表（含导入日志）

## 启动
双击 `启动.bat` 即可依次检查并启动 PostgreSQL、AI 转发服务、后端和前端；全部连接正常后自动打开系统。重复双击不会重复启动进程，运行日志集中保存在工作区的 `logs/finance-system/`。

也可在各运行依赖已就绪时分别启动后端和前端：
```bash
cd backend && dotnet run              # http://localhost:5080
cd frontend && npm install && npm run dev   # http://localhost:5173
```
前端经 Vite 代理 `/api` → 后端 5080。深链：`/?m=cvp` 直达某模块。

## 模块与数据来源
| 模块 | 说明 | 主要表 |
|---|---|---|
| 经营概览 | KPI + 管理利润表 + 产品线/事业部饼图 | fact_sales, fact_expense, dim_expense_structure |
| 明细查询 | 业务表检索、预览、整表 CSV 导出及安全 CSV/XLSX 覆盖/追加导入（校验、确认、快照） | 允许访问的业务表 |
| 现金流量 | 本期正负发生额、本年累计、分类目录和流水明细 | fact_cash_flow |
| 库存分析 | 存货总额/分类/呆滞 + 三类库龄饼图 + 呆滞TOP | fact_inventory_aging, dim_item_master, dim_inventory_cost_mapping |
| 本量利分析 | 边际贡献/保本/安全边际 + CVP图 + SKU盈亏 | fact_sales, fact_expense, dim_expense_structure |
| SKU 盈利 | SKU 直接贡献、费用分摊、经营利润和标准成本偏差 | fact_sales, fact_expense, fact_standard_cost |
| 生产成本分析 | 入库产值/单位成本/标准差异/人工工时去向与勾稽/委外报废 + 趋势 | fact_finished_goods_receipt, dim_product_price, fact_standard_cost, dim_standard_hours, fact_payroll, fact_labor_allocation, dim_labor_activity, fact_outsourcing_receipt |
| 委外付款 | 供应商、工艺、价格匹配、报废扣款和付款明细 | fact_outsourcing_receipt, dim_outsourcing_price |
| 采购分析 | 月度采购、供应商趋势/集中度、退货与开票覆盖、同品号跨月价格变化 | fact_purchase_detail |
| AI 分析 | 可追溯结论、数据来源/口径、明细跳转和异常 Top10 | 业务事实表 + llm_config |
| 报告中心 | 采集 AI 结论拼装报告 | ai_report |
| 预算管理 | 编制/填报/审批 三环节 | app_budget |
| 账号设置 | 角色 × 模块权限矩阵 | app_user |
| 数据质量 | 缺字段、重复、日期、金额及关联完整性检查 | 全部业务表 |
| 运行监控 | 异常日志、接口耗时、慢请求和慢 SQL | 系统日志 + pg_stat_* |
| 数据库备份 | 每日备份、保留策略和临时库恢复演练 | PostgreSQL + pg_dump/pg_restore |
| 大模型配置 | 多厂商模型 CRUD，设默认 | llm_config |

## 后端接口（backend/Program.cs）
- 分析：`/api/overview` `/api/cashflow` `/api/inventory2` `/api/cvp` `/api/sku-profitability` `/api/production` `/api/outsourcing-payment` `/api/purchase-analysis`
- AI：`POST /api/ai/analyze`、`POST /api/ai/stream`、`GET /api/ai/insights`
- 治理：`/api/data-quality` `/api/monitoring` `/api/database-backups`
- 应用：`/api/llm` `/api/reports` `/api/budget` `/api/users`

## CSV 导入兼容

- 系统导出的 CSV 使用目标表真实字段数；WPS/Excel 编辑后若把末尾空白列保存为每行末尾逗号，导入端会在确认该列整列为空后自动删除。附加列只要存在实际内容仍会拒绝，避免静默丢数据。
- 工时类数据源表头可带小时单位，例如 `单位工时（h）`、`单位工时(h)`、`总工时（h）` 或 `总工时(h)`，导入时会自动映射到数据库标准列名。
- 所有正式导入仍先执行事务内预检，再经过二次确认、原表快照和导入后业务校验。

## 成品 SKU CSV

- `dim_product` 只维护 `SKU、SKU2、品号、中文名、产品类别、品类`，不再保存未税单价或易飞含税价。
- 新增产品时先导入成品 SKU 主数据，再向 `dim_product_price` 追加对应的公司、未税单价、生效日期和价格版本；销售与生产不再从主数据取价。
- 新版 5 列文件若含 WPS 常见的裸英寸双引号、中文名英文逗号或单元格内换行，导入端会按 SKU、SKU2 和末尾产品类别恢复，品号允许为空，不会误要求价格尾列。
- 系统兼容原 5 列文件（品类留空）和旧版 7 列成品 SKU 文件：导入时会修复 WPS 常见的商品名逗号、未转义英寸双引号和单元格内换行，但会忽略其中两个旧价格列。需要预先转换时可运行：`node tools/normalize_dim_product_csv.mjs <输入CSV> <输出CSV>`。

## 成品销售价格历史
- `dim_product_price` 按 `SKU + 公司 + 生效日期` 维护版本，使用半开区间 `[生效日期, 失效日期)`；销售按订单日期和公司匹配，生产按入库日期匹配。
- 成品生产入库源表没有公司字段，因此生产入库产值只读取 `公司=全部/all` 的启用价格，依次按 SKU、品号映射 SKU、SKU2 匹配。
- 成品生产入库产值=`生产入库数量 × 入库日期有效的未税单价`；价格未匹配的入库量在生产页面单独披露，不以成品主数据价格兜底。
- 成品生产卡片三项成本统一按 SKU2 和入库日期匹配有效的 `fact_standard_cost`：标准直接材料、标准委外加工分别取对应分项，标准人工取机加人工与包装人工之和，均乘生产入库数量；缺失或歧义成本单列未匹配数量。

## 销售标准成本快照
- `fact_standard_cost` 按 `SKU2 + 生效日期` 维护版本，使用半开区间 `[生效日期, 失效日期)`；旧数据自动初始化为 `STANDARD-INIT / 1900-01-01`。
- 销售导入只需提供销售业务字段，系统按订单日期匹配标准成本，并将四项单位成本乘销量后写入 `fact_sales` 的四项成本快照。
- 未匹配标准成本的销售导入会整批停止并返回可导出明细，不允许以零成本进入利润分析。
- 明细查询选择“销售明细”后，可按单月预检、导出未匹配 SKU2 并受控重算；重算前自动备份整张销售表，未匹配时不修改任何记录。

## 委外付款计价
- `dim_outsourcing_price` 按供应商、工艺、委外进货品名和生效期间维护价格；品名为空表示供应商＋工艺通用价，填写品名时品名专用价优先。
- 支持按件和按重量两种计价：按件应付=`计价数量 × 单件价格`；按重量应付=`计价数量 × SKU 单位重量 × 元/KG 单价`，退货反向冲减。
- `dim_outsourcing_weight` 仅供按重量记录使用；按件记录不要求维护重量。付款页面同时展示计算应付、原币价税合计和差异，并可导出逐笔价格来源。
- 旧版委外价格模板中的“品号”会在导入时兼容转换为“品名”；新模板统一使用委外进货表中的品名作为匹配键。

## 采购分析口径
- 采购净额取 `fact_purchase_detail.本币税前金额`，退货负数直接冲减；正向验收额只包含异动别为“验收”且金额为正的记录。
- 跨月未税加权价=`正向本币税前金额 ÷ 正向计价/退货数量`，提供“品号整体”和“同供应商”两种视角，用于识别供应商组合变化。
- 供应商分析展示采购额、占比、最近活跃月趋势、CR5、开票覆盖和退货率；厂区账号按 `交货仓库` 前缀隔离。
- 导入模板为 `templates/采购明细导入模板.csv`，页面执行模拟校验、二次确认和原表快照后才正式导入。

## 关键口径
- 期间：`订单时间`/`月份`/`日期` 为文本月末日期，按 `substring(...,1,7)` 过滤
- 标准成本差异：**仅料+委外可比**——实际(材料成本+加工费用) vs 生产入库量×标准(直接材料+委外加工)。ERP 工时不准使入库表人工/制造费用/单位生产成本失真，不做 SKU 级差异；人工看机加效率、制造费用看期间 P&L
- 机加效率：Σ(半成品入库 × 单位工时) ÷ 分摊后的机加正常生产及返工作业工时；按月份＋用工性质逐池勾稽，未维护或差异超过容差的池整池回退到薪资机加组「生产-直接人工」总工时
- 实际包装人工参考：包装组本组正常生产薪资加机加支援包装人工，仅用于人工分摊和效率参考，不进入成品卡片的标准人工

## 已知与待办
- 机加工时利用率偏低：半成品品号与单位工时表仅约 44% 能匹配（数据覆盖问题，非计算错误）
- 已启用 HttpOnly 会话、CSRF、PBKDF2、服务端模块与数据范围鉴权、AI 分钟级限流/用量审计及会话与报告隔离；内部部署明确不设每日 AI 费用上限。上云前仍需启用 HTTPS Secure Cookie、为生产等数据补充厂区维度、启用分布式限流，并把数据库备份同步到异机/对象存储

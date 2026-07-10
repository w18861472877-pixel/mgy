# 财务经营分析系统

汽车外饰件代工厂经营分析系统。当前版本 **v0.4.0**，18 个功能模块已接入真实 PostgreSQL 数据。

## 技术栈
- 前端：Vue 3 + Vite + ECharts（`frontend/`，端口 5173）
- 后端：ASP.NET Core (.NET 10) + Npgsql + Dapper（`backend/`，端口 5080）
- 数据库：PostgreSQL（`localhost:5433` / 库 `postgres`），当前 37 张公共数据表

## 启动
双击 `启动.bat`，或分别：
```bash
cd backend && dotnet run              # http://localhost:5080
cd frontend && npm install && npm run dev   # http://localhost:5173
```
前端经 Vite 代理 `/api` → 后端 5080。深链：`/?m=cvp` 直达某模块。

## 模块与数据来源
| 模块 | 说明 | 主要表 |
|---|---|---|
| 经营概览 | KPI + 管理利润表 + 产品线/事业部饼图 | fact_sales, fact_expense, dim_expense_structure |
| 明细查询 | 业务事实表与维度表检索、预览及 CSV 导入 | 允许访问的业务表 |
| 现金流量 | 本期正负发生额、本年累计、分类目录和流水明细 | fact_cash_flow |
| 库存分析 | 存货总额/分类/呆滞 + 三类库龄饼图 + 呆滞TOP | fact_inventory_aging |
| 本量利分析 | 边际贡献/保本/安全边际 + CVP图 + SKU盈亏 | fact_sales, fact_expense, dim_expense_structure |
| SKU 盈利 | SKU 直接贡献、费用分摊、经营利润和标准成本偏差 | fact_sales, fact_expense, fact_standard_cost |
| 生产成本分析 | 单位成本/标准差异/工时利用率/委外报废 + 趋势 | fact_finished_goods_receipt, fact_standard_cost, dim_standard_hours, fact_payroll, fact_outsourcing_receipt |
| 委外付款 | 供应商、工艺、价格匹配、报废扣款和付款明细 | fact_outsourcing_receipt, dim_outsourcing_price |
| AI 分析 | 可追溯结论、数据来源/口径、明细跳转和异常 Top10 | 业务事实表 + llm_config |
| 报告中心 | 采集 AI 结论拼装报告 | ai_report |
| 预算管理 | 编制/填报/审批 三环节 | app_budget |
| 账号设置 | 角色 × 模块权限矩阵 | app_user |
| 数据质量 | 缺字段、重复、日期、金额及关联完整性检查 | 全部业务表 |
| 运行监控 | 异常日志、接口耗时、慢请求和慢 SQL | 系统日志 + pg_stat_* |
| 数据库备份 | 每日备份、保留策略和临时库恢复演练 | PostgreSQL + pg_dump/pg_restore |
| 大模型配置 | 多厂商模型 CRUD，设默认 | llm_config |

## 后端接口（backend/Program.cs）
- 分析：`/api/overview` `/api/cashflow` `/api/inventory2` `/api/cvp` `/api/sku-profitability` `/api/production`
- AI：`POST /api/ai/analyze`、`POST /api/ai/stream`、`GET /api/ai/insights`
- 治理：`/api/data-quality` `/api/monitoring` `/api/database-backups`
- 应用：`/api/llm` `/api/reports` `/api/budget` `/api/users`

## 关键口径
- 期间：`订单时间`/`月份`/`日期` 为文本月末日期，按 `substring(...,1,7)` 过滤
- 标准成本差异：实际**主成本**(材料+人工+加工费用，不含制造费用) vs 标准 `单位成本`，口径对齐
- 机加效率：Σ(半成品入库 × 单位工时) ÷ 薪资机加组「生产-直接人工」总工时（按月）

## 已知与待办
- 机加工时利用率偏低：半成品品号与单位工时表仅约 44% 能匹配（数据覆盖问题，非计算错误）
- 上云前需将轻量请求头鉴权升级为服务端会话或 JWT，并把数据库备份同步到异机/对象存储

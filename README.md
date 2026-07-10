# 财务经营分析系统

汽车外饰件代工厂经营分析系统。**9 个模块已全部端到端打通**（真实 PG 数据）。

## 技术栈
- 前端：Vue 3 + Vite + ECharts（`frontend/`，端口 5173）
- 后端：ASP.NET Core (.NET 10) + Npgsql + Dapper（`backend/`，端口 5080）
- 数据库：PostgreSQL（`localhost:5433` / 库 `postgres`），22 张业务表 + 4 张应用表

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
| 库存分析 | 存货总额/分类/呆滞 + 三类库龄饼图 + 呆滞TOP | fact_inventory_aging |
| 本量利分析 | 边际贡献/保本/安全边际 + CVP图 + SKU盈亏 | fact_sales, fact_expense, dim_expense_structure |
| 生产成本分析 | 单位成本/标准差异/工时利用率/委外报废 + 趋势 | fact_finished_goods_receipt, fact_standard_cost, dim_standard_hours, fact_payroll, fact_outsourcing_receipt |
| AI 分析 | 数据接地的归因分析（规则引擎，可切真实大模型） | ComputeOverview + llm_config |
| 报告中心 | 采集 AI 结论拼装报告 | ai_report |
| 预算管理 | 编制/填报/审批 三环节 | app_budget |
| 账号设置 | 角色 × 模块权限矩阵 | app_user |
| 大模型配置 | 多厂商模型 CRUD，设默认 | llm_config |

## 后端接口（backend/Program.cs）
- 分析：`/api/overview` `/api/inventory` `/api/cvp` `/api/production`（均带 `?period=`）
- AI：`POST /api/ai/analyze`（无 Key 用规则引擎，有 Key 走 OpenAI 兼容接口）
- 应用：`/api/llm` `/api/reports` `/api/budget` `/api/users`（含增改/审批/设默认）

## 关键口径
- 期间：`订单时间`/`月份`/`日期` 为文本月末日期，按 `substring(...,1,7)` 过滤
- 标准成本差异：实际**主成本**(材料+人工+加工费用，不含制造费用) vs 标准 `单位成本`，口径对齐
- 机加效率：Σ(半成品入库 × 单位工时) ÷ 薪资机加组「生产-直接人工」总工时（按月）

## 已知与待办
- 机加工时利用率偏低：半成品品号与单位工时表仅约 44% 能匹配（数据覆盖问题，非计算错误）
- 待补：上期/预算对比列、鉴权登录、后端分层(Controller/Service/DTO)、AI 接真实大模型 Key

# 财务经营分析系统

> 安全基线（2026-07-14）：已启用 HttpOnly/SameSite 会话 Cookie、CSRF、服务端模块与 `data_scope` 鉴权、AI 会话与报告隔离、限流/日额度、持久化 HMAC 的 AI 风险审计，以及由 Windows DPAPI 密钥环保护的模型 API Key 静态加密。密钥环已迁移到受 ACL 保护的 `C:\ProgramData\FinanceApi\security-keys` 并在同级 `backups` 目录留有校验备份。缺少可验证组织维度的数据源对受限账号采用安全拒绝；部署到 HTTPS 环境时必须设置 `Security:Cookies:Secure=true`。

汽车外饰件代工厂经营分析系统。当前版本 **v0.6.1**，18 个功能模块已接入真实 PostgreSQL 数据。

## 技术栈
- 前端：Vue 3 + Vite + ECharts（`frontend/`，端口 5173）
- 后端：ASP.NET Core (.NET 10) + Npgsql + Dapper（`backend/`，端口 5080）
- 数据库：PostgreSQL（`localhost:5433` / 库 `postgres`），当前 44 张公共数据表（含导入日志）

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
| 明细查询 | 业务表检索、预览及安全 CSV/XLSX 覆盖/追加导入（校验、确认、快照） | 允许访问的业务表 |
| 现金流量 | 本期正负发生额、本年累计、分类目录和流水明细 | fact_cash_flow |
| 库存分析 | 存货总额/分类/呆滞 + 三类库龄饼图 + 呆滞TOP | fact_inventory_aging |
| 本量利分析 | 边际贡献/保本/安全边际 + CVP图 + SKU盈亏 | fact_sales, fact_expense, dim_expense_structure |
| SKU 盈利 | SKU 直接贡献、费用分摊、经营利润和标准成本偏差 | fact_sales, fact_expense, fact_standard_cost |
| 生产成本分析 | 单位成本/标准差异/人工工时去向与勾稽/委外报废 + 趋势 | fact_finished_goods_receipt, fact_standard_cost, dim_standard_hours, fact_payroll, fact_labor_allocation, dim_labor_activity, fact_outsourcing_receipt |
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
- 机加效率：Σ(半成品入库 × 单位工时) ÷ 分摊后的机加正常生产及返工作业工时；按月份＋用工性质逐池勾稽，未维护或差异超过容差的池整池回退到薪资机加组「生产-直接人工」总工时
- 包装人工：包装组本组正常生产归入成品包装人工；机加组支援包装的人工作为转入增量，包装组本组薪资不重复加总

## 已知与待办
- 机加工时利用率偏低：半成品品号与单位工时表仅约 44% 能匹配（数据覆盖问题，非计算错误）
- 已启用 HttpOnly 会话、CSRF、PBKDF2、服务端模块与数据范围鉴权、AI 限流/日额度/风险审计及会话与报告隔离；上云前仍需启用 HTTPS Secure Cookie、为生产等数据补充厂区维度、启用分布式限流，并把数据库备份同步到异机/对象存储

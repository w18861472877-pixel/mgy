# 自动化测试

## 清空当前表

先执行 `dotnet build backend/FinanceApi.csproj --no-restore -o ../.build/detail-clear-check`，再执行 `node tests/test-detail-clear.mjs`。测试启动独立 PostgreSQL 集群（55449）和从正式代码提取的接口（55450），验证权限、确认目标、表名校验、原表备份、操作日志、只清空当前表、外键失败回滚、备份失败保留原数据和空表。结束后关闭测试进程，不连接业务数据库；Windows 需允许 PostgreSQL 创建受限令牌。文件内部冲突提示的回归在 `dotnet run --project tests/bom/Bom.Tests.csproj --no-restore` 中。

## 品号覆盖保留历史引用

先构建 Release 后端，再运行 `node tests/test-item-master-replace.mjs`。默认引用 `backend/bin/Release/net10.0`，可通过 `FINANCE_TEST_RUNTIME` 指定发布目录。测试使用既有受限数据库连接，创建同名临时表遮蔽业务表；验证新资料覆盖、缺失历史引用保留、重复库龄去重、不引用旧品号删除、批量一致性、幂等和回滚，共 8 项。测试结束整体回滚，不写业务数据。

## 生产直接人工人数

先执行 `dotnet build backend/FinanceApi.csproj --no-restore -o ../.build/production-headcount/backend`，再执行 `node tests/test-production-headcount.mjs`。使用现有受限数据库连接，在事务临时表中运行正式薪资汇总 SQL 和月份选择逻辑，检查直接/间接人工隔离、各用工性质合计、空人数、月份格式、单月/多月/整年/空期间，以及跨年无年份月份排除；结束回滚，不创建登录会话、不改业务数据。

## 默认：应用数据只读

运行完整构建和默认只读冒烟测试：

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1
```

只执行默认只读检查、不重复构建：

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1 -SkipBuild
```

默认模式不会发送任何 `POST`、`PUT`、`PATCH` 或 `DELETE` 请求，不会登录，不会创建会话、报告、对话或模型配置，不会调用数据导入/重算写接口，也不会调用真实 AI 模型。统一请求层会直接拒绝误放到只读测试里的写请求。完整命令的编译输出只写入每次运行专属的 `tests/.artifacts` 临时目录，结束后清理，不会覆盖或删除已有的 `frontend/dist`。它只执行：

- 前后端可访问性和数据库健康检查；
- 匿名访问等无写入安全检查；
- 前端、后端和迁移脚本的静态回归检查。

需要登录的接口测试会显示为 `SKIP`，不会伪装成已经通过。

## 显式集成测试

集成测试会创建服务器会话，调用带事务回滚的数据导入预检，并可能创建带唯一运行标记的临时报告、对话和模型配置。只应对本机隔离测试环境运行：

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1 `
  -SkipBuild -Integration -ConfirmMutations
```

真实模型调用默认仍然关闭。确实需要验证流式模型和设计模型、并接受可能产生的费用时，再增加：

```powershell
-LiveModel
```

脚本会登记每个成功登录的会话和临时资源，并在测试失败、正常结束、`Ctrl+C` 或终止信号时执行统一清理。临时资源使用 `finance-smoke-...` 唯一标记，单项测试也使用 `try/finally` 清理。会话通过注销失效，但服务器可能按安全审计策略保留已撤销的会话行和审计记录；操作系统被强制关机或进程被直接杀死时，任何程序都无法保证执行清理。因此集成测试仍应使用可丢弃的测试数据库。

默认禁止对远程地址执行集成测试。确认远程目标是隔离测试环境后，才可同时使用 `-AllowRemote`；不要对生产云端运行集成测试。

## 环境变量

默认测试本机 `http://127.0.0.1:5080/api` 和 `http://127.0.0.1:5173`。云端或其他账号可通过环境变量覆盖：

- `FINANCE_API_URL`
- `FINANCE_FRONTEND_URL`
- `FINANCE_TEST_USER`
- `FINANCE_TEST_PASSWORD`
- `FINANCE_SUMMARY_TEST_USER` / `FINANCE_SUMMARY_TEST_PASSWORD`（仅汇总账号）
- `FINANCE_COMPANY_TEST_USER` / `FINANCE_COMPANY_TEST_PASSWORD`（公司范围账号）
- `FINANCE_SITE_TEST_USER` / `FINANCE_SITE_TEST_PASSWORD`（厂区范围账号）
- `FINANCE_TEST_MODE`：直接运行 `run-smoke-tests.mjs` 时可设为 `read-only` 或 `integration`
- `FINANCE_TEST_CONFIRM_MUTATIONS=YES`：直接运行集成测试时必须显式设置
- `FINANCE_TEST_LIVE_MODEL=YES`：允许调用真实模型
- `FINANCE_TEST_ALLOW_REMOTE=YES`：允许对远程隔离环境执行集成测试

数据库备份检查只读取状态；实际备份和恢复演练仍需由财务总监在“数据库备份”页面手动触发。

## 导入未匹配清单回归

`node tests/test-import-unmatched.mjs` 验证完整 CSV、BOM、转义以及文件/表/重试状态清理。
`psql -X -v ON_ERROR_STOP=1 -d finance -f tests/test-import-unmatched.sql` 在事务内建立同名临时表验证实际查询，业务表只用于复制空结构，测试数据随事务回滚；不会写业务表。

## AI 销售查询专项

`dotnet run --project tests/ai-sales-query/AiSalesQuery.Tests.csproj -c Release -- backend/appsettings.json skills/mfg-cost-data/SKILL.md` 使用现有受限运行账号验证统一销售视图的发现、字段读取和查询、事业部隔离、厂区/汇总拒绝访问、只读限制，以及从实际 skill 提取的年月表达式。测试仅查询数据和创建连接内临时视图，不调用模型；禁止使用超级用户连接。

## 图片提问专项

`dotnet run --project tests/analysis-images/AnalysisImages.Tests.csproj` 验证图片数量/大小/格式、历史序列化、SDK 与 OpenAI 多模态消息以及纯文字兼容性，不调用真实模型。生产环境禁止启动迁移时，发布前运行 `database/migrations/20260916_ai_message_images.sql`。

## CVP 四项成本专项核对

`tests/test-cvp-four-costs.py` 在应用服务器以 root 运行，使用本机 PostgreSQL 只读事务独立汇总四项销售成本，并对账 `/api/cvp` 的收入、固定成本、边际贡献、保本指标和每个 SKU。涵盖 2026-05/06/08、空期间与全部/机加生产部/工装组共 12 组。`--baseline` 核对本次上线前“四项成本作为变动成本、固定成本尚未加回原变动费用池”的基线；默认验证费用池转入固定成本、总成本不漏计且不重复。

脚本为已有启用管理员创建一个 5 分钟验证会话，在 `finally` 中删除；不修改业务数据，不修改账号。此脚本属于发布专项验证，不加入默认无登录只读冒烟。

## 基础资料整批导入导出专项

- `node tests/test-detail-batch-ui.mjs` 验证选择、预检/确认、取消、错误恢复和模式切换。
- `node tests/prepare-batch-test.mjs` 将生产批量处理器和校验函数原样提取到 `D:/mgy/.build/detail-batch-test` 测试宿主。此测试宿主仅绑定 `127.0.0.1:55440`，数据库必须使用隔离测试集群 `127.0.0.1:55439`，禁止连接业务库。
- 编译并启动测试宿主后，`node tests/test-detail-batch.mjs` 验证真实数据库事务、失败回滚、外键保护、备份、ZIP回导、空表、追加及无效上传。需空的隔离测试库和本机 PostgreSQL 工具；测试数据仅留在隔离库。
- 完成后停止测试宿主和隔离 PostgreSQL。正式导入不得用于线上冒烟测试。

## 材料核价单导入（2026-09-29）

- `node tests/test-material-price.mjs [原始.xls 对应.xlsx]`：使用实际后端解析器和 CSV 解码器，检查同名列、标识符、日期、金额精度、编码及重复行；可选文件参数核对 148 行来源数据。先将后端构建至 `../.build/material-price-check`。
- `node tests/test-material-price-ui.mjs`：入口、格式选择及模板链接状态。
- `node tests/test-material-price-batch.mjs`：仅连接 55439 隔离 PostgreSQL 和 55440 测试服务，验证材料核价批量预检/提交/回滚。先运行现有批量测试准备脚本、迁移及解析器检查生成 actual.csv；禁止连接正式数据库运行该测试。

## 销售明细品类

`node tests/test-sales-category-trend.mjs` 验证品类关键词搜索及 SKU、品名、产品类别、状态组合。
`node tests/test-sales-detail-category.mjs` 从正式后端提取明细 SQL，使用本机 PostgreSQL 连接环境变量（PGHOST、PGPORT、PGUSER、PGDATABASE、PGPASSWORD）核对真实销售金额、数量与行数，并在事务临时表中验证精确 SKU 优先、唯一 SKU2 回退、品类冲突、空品类和退货；结束回滚，不写业务表。

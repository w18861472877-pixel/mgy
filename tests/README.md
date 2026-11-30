# 自动化测试与核心回归

`tests/` 仅保留长期维护的核心回归与只读冒烟套件，不再堆叠一次性验收脚本或源码文本切片脚本。历史一次性脚本均已留档于 Git 历史（提交 `a2c8bea` 及之前），按需可随时检索。

## 1. 默认：应用数据只读（推荐每次改动后运行）

运行完整前后端构建和默认只读冒烟测试：

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1
```

跳过构建、仅执行只读检查：

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1 -SkipBuild
```

默认模式严格只读：不发送 `POST`/`PUT`/`PATCH`/`DELETE` 请求，不登录、不写库、不调用真实 AI 模型；需要登录的接口测试会显示为 `SKIP`，不会伪装成已通过。构建产物写入临时目录 `tests/.artifacts/` 并在结束后自动清理，不会覆盖或删除已有的 `frontend/dist`。

## 2. 显式集成测试（仅限可丢弃的隔离环境）

集成测试会创建服务器会话、调用带事务回滚的导入预检及临时资源，结束后会自动注销并清理临时资源（但服务器仍可能按审计策略保留已撤销的会话行和审计记录），**严禁对生产云端运行**：

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1 -SkipBuild -Integration -ConfirmMutations
```

- 默认仍不调用真实 AI 模型；确需验证真实模型时再追加 `-LiveModel`。
- 默认禁止连接远程地址；仅在确认目标为隔离测试环境时追加 `-AllowRemote`。

### 环境变量

默认指向本机 `http://127.0.0.1:5080/api` 与 `http://127.0.0.1:5173`，可按需覆写：

- `FINANCE_API_URL` / `FINANCE_FRONTEND_URL`
- `FINANCE_TEST_USER` / `FINANCE_TEST_PASSWORD`（管理员测试账号）
- `FINANCE_SUMMARY_TEST_USER` / `FINANCE_SUMMARY_TEST_PASSWORD`（仅汇总范围账号）
- `FINANCE_COMPANY_TEST_USER` / `FINANCE_COMPANY_TEST_PASSWORD`（事业部范围账号）
- `FINANCE_SITE_TEST_USER` / `FINANCE_SITE_TEST_PASSWORD`（厂区范围账号）
- `FINANCE_TEST_MODE`（`read-only` 或 `integration`）
- `FINANCE_TEST_CONFIRM_MUTATIONS=YES` / `FINANCE_TEST_LIVE_MODEL=YES` / `FINANCE_TEST_ALLOW_REMOTE=YES`

## 3. 保留的专项核心回归

### BOM 核心核算与视图单测（无数据库依赖，秒级运行）

- 后端 BOM 解析、四项成本、价格版本与工时口径单测：
  ```powershell
  D:\mgy\.dotnet\dotnet.exe run --project tests/bom/Bom.Tests.csproj
  ```
- 前端 BOM 三列成本视图与人工汇总纯函数单测（直接导入 `frontend/src/bomCostView.js`）：
  ```powershell
  D:\mgy\.tools\node-v22.18.0-win-x64\node.exe tests/bom/cost-view.mjs
  D:\mgy\.tools\node-v22.18.0-win-x64\node.exe tests/bom/cost-result-view.mjs
  D:\mgy\.tools\node-v22.18.0-win-x64\node.exe tests/bom/labor-summary.mjs
  ```
- BOM 成本 API 权限与只读试算回归（仅 `GET` + 登录注销，需配置测试账号环境变量）：
  ```powershell
  D:\mgy\.tools\node-v22.18.0-win-x64\node.exe tests/bom/cost-api.mjs
  ```

### BOM 新旧算法精度对账

- `tests/bom-cost-regression/`：对受控测试数据比对新旧 BOM 成本算法，校验材料、委外、机加、包装与人工四项合计在 `0.000001` 容差内一致。详见 `tests/bom-cost-regression/README.md`。

### AI 销售查询安全与隔离专项

```powershell
D:\mgy\.dotnet\dotnet.exe run --project tests/ai-sales-query/AiSalesQuery.Tests.csproj -c Release -- backend/appsettings.json skills/mfg-cost-data/SKILL.md
```

验证统一销售视图发现、事业部隔离、厂区/汇总拒绝访问与只读限制，不调用真实模型。

### AI 多模态图片提问单测（无数据库依赖）

```powershell
D:\mgy\.dotnet\dotnet.exe run --project tests/analysis-images/AnalysisImages.Tests.csproj
```

验证图片数量/大小/格式校验、历史序列化与纯文字兼容性，不调用真实模型。

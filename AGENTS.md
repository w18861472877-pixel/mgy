# 财务经营分析系统 · 项目规则

汽车外饰件代工厂经营分析系统（Vue 3 + Vite + ASP.NET Core .NET 10 + PostgreSQL）。
业务背景：两厂区（丹阳、三井）、三事业部（机加生产部、工装组、时氪），产品按 SKU/SKU2 管理。

## 1. 环境与启动坐标

- **规范源码**：本目录（`D:\mgy\财务经营分析系统`），唯一有效 Git 仓库。
- **本机数据库**：PostgreSQL 18.4，`127.0.0.1:5433` / 库 `postgres`，数据目录 `D:\mgy\pgdata`（**禁止删除或跑写测试**）。
- **本机服务**：前端 `http://127.0.0.1:5173`（`/api` 代理到后端），后端 `http://127.0.0.1:5080`（健康检查 `/api/health` → `{"db":"ok"}`），AI 转发代理 `127.0.0.1:8788`。
- **启停方式**：双击/运行 `启动.bat` 或 `重启.bat`（内部调用 `tools/start_finance_system.ps1` / `restart_finance_system.ps1`）。
- **本机依赖**：`.NET 10 SDK` 在 `D:\mgy\.dotnet\dotnet.exe`；启动脚本依赖 Node 运行时与 `C:\ProgramData\FinanceApi\database-password.dpapi`。
- **云端部署**：腾讯云 `49.234.53.40`（`/opt/finance-system`）。需要上线时按需激活 `cloud-deploy` Skill，平时写业务代码无需加载部署细节。

## 2. 不可触碰的业务与生产红线

1. **`skills/` 是后端运行时强依赖，不是编程 Agent 技能**
   - `skills/mfg-cost-data/` 与 `skills/slide-design/` 由 C# 后端每次请求实时读取磁盘并注入 AI，`pnl.json` 驱动管理利润表与预算页面。文件缺失或为空会导致 AI 接口直接返回 **503**。
   - 改动业务指标/字段/口径时，检查是否需要同步 `skills/mfg-cost-data/` 和 `D:\mgy\数据字典_机加工厂.xlsx` / `数据字典.md` / `业务域地图.xlsx`。
2. **数据安全与写操作隔离**
   - 严禁对本机正式库（5433）或云端生产库运行带写入副作用的测试；导入链路必须维持「事务预检 → 二次确认 → 原表快照 → 业务校验」。
   - 覆盖主数据表（如 `dim_item_master`）时，禁止级联删除已被历史事实表引用的键。
   - 禁止输出、提交或移动 `backend/security-keys/`、DPAPI 数据库密码、模型 API Key、SSH 私钥（`D:\mgy\.deploy\finance-cloud\id_ed25519`）。
3. **SQL 索引性能铁律**
   - 关联键（SKU、SKU2、品号等）统一在**导入入库时** `btrim` 规范化；**严禁在查询 JOIN / WHERE 条件中对关联列包裹 `upper(btrim(...))`**（生产实测会使 33ms 查询退化为 35 秒全表扫描）。
4. **云端数据库权限与迁移**
   - 云端 PostgreSQL 运行账号 `financeapp` / `finance_runtime` 无 DDL 权限，`Database:RunStartupMigrations` 生产恒为 `false`。
   - 新增表、列或视图必须在 `database/migrations/` 留 SQL 迁移脚本，且上线时**显式授权给 `finance_runtime`**（该角色为 `NOINHERIT`，仅授权给 `financeapp` 不生效）。
5. **核心财务口径不凭直觉改**
   - 涉及指标公式、字段含义、BOM 规则时，**以实库 `information_schema`、源码和专项文档为准**，不凭字段名或常识猜测：
     - 本量利变动成本 = 仅销售四项标准成本快照，原变动费用池整体归入固定成本；
     - 销售导入未匹配标准成本必须整批阻断，严禁以 0 成本进入利润分析；
     - 标准成本差异仅「料 + 委外」可比（不做 SKU 级人工/制费差异）；
     - BOM 人工以本品号工艺路线「厂内」工序为唯一入口，缺项显式披露不猜 0，父子汇总行严禁二次相加。
6. **Windows 编译锁文件**
   - `FinanceApi` 运行时会锁定 DLL；修改后端并需本机生效时，先停止后端再编译（直接走 `重启.bat`）。

## 3. 工程协作习惯（反过度防御）

- **精准验证，拒绝脚本膨胀**：改动后执行常规前后端构建（`dotnet build` / `vite build`）+ 针对改动路径的精准验证即可；**不要为每次小改动新建一次性 `tests/test-*.mjs`、独立 `.csproj` 测试宿主，或在 `D:\mgy\.build/` / `outputs/` 留下编译副本和 `.inspect.ndjson` 缓存**。
- **历史交给 Git，不污染文档**：不要在 `read.md` 或 `云端部署说明.md` 顶部继续堆叠流水账式发布战报和 SHA；代码与口径变更有意义的直接写进 Git commit，需要时更新对应专项文档正文。
- **高风险动作先确认**：涉及生产部署、数据库 DDL/清表/批量改数、或大范围重构前，先简明说明影响面和回滚方式，等用户确认再执行。
- **前端检查**：需核对页面视觉或交互时，直接使用客户端内置浏览器验证，不额外堆叠一次性 Playwright 调试日志。

## 4. 按需查阅的真相源（用到再读，不预加载）

- 全模块指标口径与公式：`系统数据取值逻辑说明.md`
- BOM 核算口径与版本管理：`BOM基础数据与版本管理.md`
- 后端运行时 AI 规则与字段字典：`skills/mfg-cost-data/SKILL.md`、`skills/mfg-cost-data/reference/*.md`、`skills/slide-design/SKILL.md`
- 测试模式与环境变量：`tests/README.md`
- 历史背景参考（含过往快照，不作最新状态依据）：`read.md`、`云端部署说明.md`

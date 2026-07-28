# 自动化测试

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

# 自动化测试

运行完整构建和只读冒烟测试：

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1
```

只执行接口和关键流程测试：

```powershell
powershell -ExecutionPolicy Bypass -File .\tests\run-tests.ps1 -SkipBuild
```

默认测试本机 `http://127.0.0.1:5080/api` 和 `http://127.0.0.1:5173`。云端或其他账号可通过环境变量覆盖：

- `FINANCE_API_URL`
- `FINANCE_FRONTEND_URL`
- `FINANCE_TEST_USER`
- `FINANCE_TEST_PASSWORD`
- `FINANCE_COMPANY_TEST_PASSWORD`（公司范围测试账号 `li`，默认 `1234567890`）

测试全程只读，不会新增、修改或删除业务数据。数据库备份测试只读取状态；实际恢复演练需由财务总监在“数据库备份”页面手动触发。

---
name: cloud-deploy
description: >-
  Deploy updates for 财务经营分析系统 to the Tencent Cloud production server
  (49.234.53.40), including runtime skill hot-updates, .NET backend builds,
  Vue frontend builds, PostgreSQL migrations, health verification, and rollback.
  Use ONLY when the user asks to deploy, publish, inspect, or roll back the
  cloud production environment.
---

# 财务经营分析系统 · 腾讯云部署 Runbook

## 1. 生产环境坐标

- **服务器**：`root@49.234.53.40`（公网 `https://49.234.53.40/`）
- **SSH 私钥（必须带 `-i`）**：`D:\mgy\.deploy\finance-cloud\id_ed25519`
- **应用根目录**：`/opt/finance-system`
  - 后端：`/opt/finance-system/backend`（systemd：`finance-api.service`，`127.0.0.1:5080`）
  - 前端：`/opt/finance-system/frontend`（nginx 静态托管，HTTPS 443）
  - 运行时 Skill：`/opt/finance-system/skills/`（`mfg-cost-data/`、`slide-design/`）
- **数据库**：PostgreSQL 15.18，库名 `finance`（本地 5432，`runuser -u postgres -- psql -d finance`），运行角色 `financeapp` / `finance_runtime`（无 DDL 权限，且 `finance_runtime` 为 `NOINHERIT`）。
- **云端备份根**：`/var/backups/finance-system/<tag>/`
- **本地部署包存放**：`D:\mgy\.deploy\finance-cloud\`（仅保留最近 3 次发布包，旧包及时归档或清理；**不要把 `source/` 源码副本打进部署目录**）。

## 2. 两条部署路径（按改动类型选最轻的）

| 改动内容 | 是否编译/重启 | 部署方式 |
|---|---|---|
| 仅改 `skills/mfg-cost-data/` 或 `skills/slide-design/` | **否** | 直接 `scp -i` 覆盖 `/opt/finance-system/skills/...`，下一次 AI 请求热加载生效 |
| 改 `backend/*.cs` 或 `frontend/src/*` | **是** | 从规范源码 `dotnet publish -c Release` / `pnpm build` → 打包上传 `/tmp/finance-<tag>/` → 备份 → 替换 → 健康检查 |
| 新增 `database/migrations/*.sql` | 先迁移 | 先在 `postgres` 管理员会话执行迁移，并**显式对 `finance_runtime` 授予所需表/列/视图权限**，再部署程序 |

## 3. 生产部署不可违反的硬规矩

1. **发布前先查线上真实状态**：用 SSH 实时读取线上当前文件 SHA-256、服务状态和数据库结构，**不轻信文档里的历史 SHA**。
2. **严禁覆盖运行期数据与密钥**：
   - `dotnet publish` 必须使用全新临时输出目录，打包和解包均排除 `import-backups`、`logs`、`backups`、`security-keys`、`appsettings*.json`（不覆盖线上运行配置）。
   - 服务器目录复制统一用 `cp -aT`，防止旧目录被嵌套。
   - 替换完成后务必核验 `/opt/finance-system/backend/import-backups` 属主仍为 `financeapp:financeapp`（权限 `750`）且服务账号可写。
3. **备份与自动回滚**：
   - 替换前先在 `/var/backups/finance-system/<tag>/` 备份现有后端/前端（涉及迁移时同步备份库结构或数据），并准备可一键执行的 `rollback.sh`。
   - 未经用户明确同意，**不向生产库同步本机业务数据**，也不在生产库写入测试数据。
4. **部署后最小验收清单**：
   - 本机 `http://127.0.0.1:5080/api/health` 返回 `{"db":"ok"}`；
   - 公网首页与核心受影响接口返回正常，未登录受保护接口返回 `401`；
   - `journalctl -u finance-api.service` 无启动异常；
   - 若涉及前端，确认 `index.html` 与对应 JS/CSS 指纹一致。
5. **不污染文档**：部署结果直接在对话中给出简洁汇报（tag、备份路径、回滚命令、验收结果），不再往 `read.md` 或 `云端部署说明.md` 顶部追加长篇流水账。

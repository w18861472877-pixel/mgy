@echo off
chcp 65001 >nul
echo === 启动财务经营分析系统 ===
echo 1) 确保 PG(5433) 在跑；2) 后端 :5080；3) 前端 :5173
start "FinanceApi(后端)" cmd /k "cd /d %~dp0backend && dotnet run"
timeout /t 4 >nul
start "Frontend(前端)" cmd /k "cd /d %~dp0frontend && npm run dev"
timeout /t 8 >nul
start http://localhost:5173/
echo 已启动。关闭两个命令行窗口即可停止服务。

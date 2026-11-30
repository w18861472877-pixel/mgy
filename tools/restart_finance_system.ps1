param(
    [switch]$NoBrowser,
    [switch]$KeepDatabase,
    [switch]$RestartDatabase
)

$ErrorActionPreference = "Stop"
$utf8 = New-Object System.Text.UTF8Encoding -ArgumentList $false
[Console]::OutputEncoding = $utf8

$project = Split-Path -Parent $PSScriptRoot
$workspace = Split-Path -Parent $project
$driveRoot = [System.IO.Path]::GetPathRoot($workspace)
$pgBin = Join-Path $driveRoot "pg\pgsql\bin"
$pgCtl = Join-Path $pgBin "pg_ctl.exe"
$pgIsReady = Join-Path $pgBin "pg_isready.exe"
$pgData = Join-Path $workspace "pgdata"
$pgLog = Join-Path $pgData "logfile.log"
$logDir = Join-Path $workspace "logs\finance-system"
$startScript = Join-Path $PSScriptRoot "start_finance_system.ps1"

function Test-TcpPort([int]$Port, [int]$TimeoutMilliseconds = 500) {
    $client = New-Object System.Net.Sockets.TcpClient
    $waitHandle = $null
    try {
        $pending = $client.BeginConnect("127.0.0.1", $Port, $null, $null)
        $waitHandle = $pending.AsyncWaitHandle
        if (-not $waitHandle.WaitOne($TimeoutMilliseconds, $false)) { return $false }
        $client.EndConnect($pending)
        return $true
    }
    catch {
        return $false
    }
    finally {
        if ($null -ne $waitHandle) { $waitHandle.Close() }
        $client.Close()
    }
}

function Test-Postgres {
    if (-not (Test-Path -LiteralPath $pgIsReady)) { return $false }
    & $pgIsReady -h "127.0.0.1" -p 5433 -q 2>$null
    return $LASTEXITCODE -eq 0
}

function Wait-Check(
    [string]$Name,
    [scriptblock]$Check,
    [int]$TimeoutSeconds,
    [string]$LogHint
) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    do {
        if (& $Check) {
            Write-Host "[正常] $Name" -ForegroundColor Green
            return
        }
        Start-Sleep -Milliseconds 500
    } while ((Get-Date) -lt $deadline)

    throw "$Name 启动超时。请查看日志：$LogHint"
}

function Stop-PortListener([int]$Port, [string]$Label) {
    $connections = @(Get-NetTCPConnection -State Listen -LocalPort $Port -ErrorAction SilentlyContinue)
    if ($connections.Count -eq 0) {
        if (Test-TcpPort $Port) {
            throw "$Label 仍占用端口 $Port，但无法读取进程信息。请用管理员权限重启。"
        }
        Write-Host "[跳过] $Label 未在运行" -ForegroundColor DarkGray
        return
    }

    $processIds = $connections | Select-Object -ExpandProperty OwningProcess -Unique
    foreach ($processId in $processIds) {
        try {
            Stop-Process -Id $processId -Force -ErrorAction Stop
            Write-Host "[关闭] $Label (端口 $Port, PID $processId)" -ForegroundColor Yellow
        }
        catch {
            Write-Host "[警告] 无法关闭 $Label (PID $processId): $($_.Exception.Message)" -ForegroundColor Yellow
        }
    }
    $deadline = (Get-Date).AddSeconds(5)
    while ((Test-TcpPort $Port) -and (Get-Date) -lt $deadline) {
        Start-Sleep -Milliseconds 200
    }
    if (Test-TcpPort $Port) {
        throw "$Label 仍占用端口 $Port。请用管理员权限关闭旧进程后再重启，避免继续使用旧版本。"
    }
}

function Restart-Postgres {
    if (-not (Test-Path -LiteralPath $pgCtl)) {
        throw "PostgreSQL 启动程序不存在：$pgCtl"
    }
    if (-not (Test-Path -LiteralPath (Join-Path $pgData "PG_VERSION"))) {
        throw "PostgreSQL 数据目录不存在：$pgData"
    }

    $portOpen = Test-TcpPort 5433
    $postgresHealthy = Test-Postgres

    if ($portOpen -and -not $postgresHealthy) {
        Write-Host "[检测] 数据库端口已占用但不响应，将强制重启..." -ForegroundColor Yellow
    }
    elseif ($portOpen -and $postgresHealthy) {
        Write-Host "[重启] PostgreSQL 数据库 (正常关闭后重新启动)..." -ForegroundColor Cyan
    }
    else {
        Write-Host "[启动] PostgreSQL 数据库..." -ForegroundColor Cyan
    }

    if ($portOpen) {
        $prevEap = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        & $pgCtl stop -D $pgData -m fast -w 2>$null
        if ($LASTEXITCODE -ne 0 -or (Test-TcpPort 5433)) {
            Write-Host "[提示] 快速关闭未完成，改用 immediate 模式..." -ForegroundColor Yellow
            & $pgCtl stop -D $pgData -m immediate -w 2>$null
        }
        $ErrorActionPreference = $prevEap
        if (Test-TcpPort 5433) {
            Write-Host "[提示] pg_ctl 未能释放 5433，尝试结束 postgres 进程..." -ForegroundColor Yellow
            Get-Process postgres -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep -Seconds 2
        }
        if (Test-TcpPort 5433) {
            throw "5433 端口仍被占用，无法重启 PostgreSQL。请重启电脑后再试，或手动检查 pgdata\logfile.log。"
        }
    }

    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    $arguments = 'start -D "{0}" -l "{1}" -o "-p 5433"' -f $pgData, $pgLog
    $ctl = Start-Process -FilePath $pgCtl -ArgumentList $arguments -WorkingDirectory $workspace `
        -WindowStyle Hidden -PassThru -RedirectStandardOutput 'NUL' `
        -RedirectStandardError (Join-Path $logDir 'pgctl-start.err.log')
    if (-not $ctl.WaitForExit(60000)) { throw "PostgreSQL 启动命令超时。请查看日志：$pgLog" }
    $startExit = $ctl.ExitCode
    $ctl.Dispose()
    $ErrorActionPreference = $prevEap
    if ($startExit -ne 0 -and -not (Test-TcpPort 5433)) {
        throw "PostgreSQL 启动失败。请查看日志：$pgLog"
    }
    Wait-Check "数据库 127.0.0.1:5433" { Test-Postgres } 45 $pgLog
}

$launcherMutex = New-Object System.Threading.Mutex($false, "Local\FinanceAnalysisSystemLauncher")
$mutexAcquired = $false
$exitCode = 0

try {
    Write-Host ""
    Write-Host "财务经营分析系统 · 关闭并重启" -ForegroundColor Cyan
    Write-Host "================================" -ForegroundColor DarkCyan

    try {
        $mutexAcquired = $launcherMutex.WaitOne(0)
    }
    catch [System.Threading.AbandonedMutexException] {
        $mutexAcquired = $true
    }

    if (-not $mutexAcquired) {
        Write-Host "[等待] 另一个启动/重启窗口正在运行，请稍候..." -ForegroundColor Yellow
        try {
            $mutexAcquired = $launcherMutex.WaitOne([TimeSpan]::FromMinutes(3))
        }
        catch [System.Threading.AbandonedMutexException] {
            $mutexAcquired = $true
        }
        if (-not $mutexAcquired) {
            throw "另一个启动/重启窗口仍在运行，请关闭旧窗口后再双击一次。"
        }
    }

    New-Item -ItemType Directory -Path $logDir -Force | Out-Null

    Write-Host "[步骤 1/2] 正在关闭前后端服务..." -ForegroundColor Cyan
    Stop-PortListener 5173 "前端 Vite"
    Stop-PortListener 5080 "后端 API"
    Stop-PortListener 8788 "AI 转发"

    if ($KeepDatabase -and $RestartDatabase) {
        throw "-KeepDatabase 与 -RestartDatabase 不能同时使用。"
    }
    if ($KeepDatabase -and -not (Test-Postgres)) {
        throw "数据库未就绪，无法保留现有实例。请去掉 -KeepDatabase 或手动修复 PostgreSQL。"
    }
    if ($RestartDatabase -or -not (Test-Postgres)) {
        Write-Host "[步骤 2/2] 正在重启数据库并重新拉起全部服务..." -ForegroundColor Cyan
        Restart-Postgres
    } else {
        Write-Host "[步骤 2/2] 数据库正常，保留运行中的实例，直接启动服务..." -ForegroundColor DarkGreen
    }

    Write-Host "================================" -ForegroundColor DarkCyan
    Write-Host "[继续] 调用一键启动脚本完成编译与健康检查..." -ForegroundColor Cyan
    Write-Host ""

    if (-not (Test-Path -LiteralPath $startScript)) {
        throw "找不到一键启动脚本：$startScript"
    }

    if ($mutexAcquired) {
        $launcherMutex.ReleaseMutex()
        $mutexAcquired = $false
    }

    $startArgs = @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", $startScript)
    if ($NoBrowser) { $startArgs += "-NoBrowser" }
    & powershell.exe @startArgs
    $exitCode = $LASTEXITCODE
}
catch {
    Write-Host ""
    Write-Host "重启失败：$($_.Exception.Message)" -ForegroundColor Red
    Write-Host "数据库日志：$pgLog" -ForegroundColor Yellow
    $exitCode = 1
}
finally {
    if ($mutexAcquired) {
        $launcherMutex.ReleaseMutex()
    }
    $launcherMutex.Dispose()
}

exit $exitCode

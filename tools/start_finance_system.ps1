param(
    [switch]$NoBrowser
)

$ErrorActionPreference = "Stop"
$utf8 = New-Object System.Text.UTF8Encoding -ArgumentList $false
[Console]::OutputEncoding = $utf8

$project = Split-Path -Parent $PSScriptRoot
$workspace = Split-Path -Parent $project
$driveRoot = [System.IO.Path]::GetPathRoot($workspace)
$backend = Join-Path $project "backend"
$frontend = Join-Path $project "frontend"
$pgBin = Join-Path $driveRoot "pg\pgsql\bin"
$pgCtl = Join-Path $pgBin "pg_ctl.exe"
$pgIsReady = Join-Path $pgBin "pg_isready.exe"
$pgData = Join-Path $workspace "pgdata"
$pgLog = Join-Path $pgData "logfile.log"
$dotnet = Join-Path $workspace ".dotnet\dotnet.exe"
if (-not (Test-Path -LiteralPath $dotnet)) {
    $dotnetCommand = Get-Command dotnet.exe -ErrorAction SilentlyContinue
    if ($null -ne $dotnetCommand) { $dotnet = $dotnetCommand.Source }
}
$backendProject = Join-Path $backend "FinanceApi.csproj"
$backendDll = Join-Path $backend "bin\Debug\net10.0\FinanceApi.dll"
$databasePasswordFile = "C:\ProgramData\FinanceApi\database-password.dpapi"

function Resolve-NodeExecutable([string]$WorkspaceDir) {
    if (-not [string]::IsNullOrWhiteSpace($env:FINANCE_NODE_EXE) -and (Test-Path -LiteralPath $env:FINANCE_NODE_EXE)) {
        return $env:FINANCE_NODE_EXE
    }

    $standardCandidates = @(
        (Join-Path $env:ProgramFiles "nodejs\node.exe"),
        (Join-Path ${env:ProgramFiles(x86)} "nodejs\node.exe")
    ) | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }
    foreach ($candidate in $standardCandidates) {
        if (Test-Path -LiteralPath $candidate) { return $candidate }
    }

    $toolsDir = Join-Path $WorkspaceDir ".tools"
    if (Test-Path -LiteralPath $toolsDir) {
        $bundledNode = Get-ChildItem -LiteralPath $toolsDir -Directory -Filter "node-*" -ErrorAction SilentlyContinue |
            Sort-Object {
                if ($_.Name -match 'v?(\d+)\.(\d+)\.(\d+)') {
                    [version]("$($Matches[1]).$($Matches[2]).$($Matches[3])")
                }
                else {
                    [version]"0.0.0"
                }
            } -Descending |
            ForEach-Object { Join-Path $_.FullName "node.exe" } |
            Where-Object { Test-Path -LiteralPath $_ } |
            Select-Object -First 1
        if (-not [string]::IsNullOrWhiteSpace($bundledNode)) { return $bundledNode }
    }

    $pathNodes = @(Get-Command node.exe -All -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -Unique)
    $preferredPathNode = $pathNodes |
        Where-Object { $_ -notmatch '[\\/]\.workbuddy[\\/]|[\\/]\.cache[\\/]' } |
        Select-Object -First 1
    if (-not [string]::IsNullOrWhiteSpace($preferredPathNode)) { return $preferredPathNode }

    return ($pathNodes | Select-Object -First 1)
}

$node = Resolve-NodeExecutable $workspace

$proxyScript = Join-Path $PSScriptRoot "ai_https_proxy.mjs"
$viteScript = Join-Path $frontend "node_modules\vite\bin\vite.js"
$frontendUrl = "http://127.0.0.1:5173/"
$logDir = Join-Path $workspace "logs\finance-system"
$proxyOutLog = Join-Path $logDir "ai-https-proxy.out.log"
$proxyErrLog = Join-Path $logDir "ai-https-proxy.err.log"
$backendOutLog = Join-Path $logDir "finance-api.out.log"
$backendErrLog = Join-Path $logDir "finance-api.err.log"
$viteOutLog = Join-Path $logDir "vite.out.log"
$viteErrLog = Join-Path $logDir "vite.err.log"

function Require-Path([string]$Path, [string]$Label) {
    if ([string]::IsNullOrWhiteSpace($Path) -or -not (Test-Path -LiteralPath $Path)) {
        throw "$Label 不存在：$Path"
    }
}

function Test-Postgres {
    & $pgIsReady -h "127.0.0.1" -p 5433 -q 2>$null
    return $LASTEXITCODE -eq 0
}

function Test-PostgresServerRunning {
    & $pgCtl status -D $pgData *> $null
    return $LASTEXITCODE -eq 0
}

function Start-Postgres {
    $arguments = 'start -D "{0}" -l "{1}" -o "-p 5433"' -f $pgData, $pgLog
    $ctl = Start-Process -FilePath $pgCtl -ArgumentList $arguments -WorkingDirectory $workspace `
        -WindowStyle Hidden -PassThru -RedirectStandardOutput 'NUL' `
        -RedirectStandardError (Join-Path $logDir 'pgctl-start.err.log')
    if (-not $ctl.WaitForExit(60000)) { throw "PostgreSQL 启动命令超时。请查看日志：$pgLog" }
    $startExit = $ctl.ExitCode
    $ctl.Dispose()
    if ($startExit -ne 0 -and -not (Test-TcpPort 5433)) {
        throw "PostgreSQL 启动失败。请查看日志：$pgLog"
    }
}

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

function Test-Http([string]$Uri, [string]$ExpectedText = "") {
    try {
        $response = Invoke-WebRequest -Uri $Uri -UseBasicParsing -TimeoutSec 3
        if ([int]$response.StatusCode -lt 200 -or [int]$response.StatusCode -ge 400) { return $false }
        if ($ExpectedText -and $response.Content -notlike "*$ExpectedText*") { return $false }
        return $true
    }
    catch {
        return $false
    }
}

function Test-ProxyUpstream([string]$Uri) {
    try {
        $response = Invoke-WebRequest -Uri $Uri -UseBasicParsing -TimeoutSec 8
        return [int]$response.StatusCode -ge 200 -and [int]$response.StatusCode -lt 500
    }
    catch {
        $response = $_.Exception.Response
        if ($null -eq $response) { return $false }
        $status = [int]$response.StatusCode
        return $status -ge 200 -and $status -lt 500
    }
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

function Test-Or-Warn(
    [string]$Name,
    [scriptblock]$Check
) {
    if (& $Check) {
        Write-Host "[正常] $Name" -ForegroundColor Green
        return
    }

    Write-Host "[提示] $Name 暂时不可用，不影响系统其他功能；网络恢复后可直接使用。" -ForegroundColor Yellow
}

function Start-LoggedProcess(
    [string]$FilePath,
    [string[]]$Arguments,
    [string]$WorkingDirectory,
    [string]$OutLog,
    [string]$ErrLog
) {
    Start-Process -FilePath $FilePath `
        -ArgumentList $Arguments `
        -WorkingDirectory $WorkingDirectory `
        -RedirectStandardOutput $OutLog `
        -RedirectStandardError $ErrLog `
        -WindowStyle Hidden | Out-Null
}

function Test-BackendBuildRequired {
    if (-not (Test-Path -LiteralPath $backendDll)) { return $true }
    $dllTime = (Get-Item -LiteralPath $backendDll).LastWriteTimeUtc
    $latestSource = Get-ChildItem -LiteralPath $backend -Recurse -File |
        Where-Object {
            $_.Extension -in ".cs", ".csproj" -and
            $_.FullName -notmatch '[\\/](bin|obj)[\\/]'
        } |
        Sort-Object LastWriteTimeUtc -Descending |
        Select-Object -First 1
    return $null -ne $latestSource -and $latestSource.LastWriteTimeUtc -gt $dllTime
}

function Ensure-BackendBuild {
    if (Test-BackendBuildRequired) {
        Write-Host "[启动] 正在编译后端，请稍候……" -ForegroundColor Cyan
        & $dotnet build $backendProject -c Debug
        if ($LASTEXITCODE -ne 0) { throw "后端编译失败。" }
    }
}

$launcherMutex = New-Object System.Threading.Mutex($false, "Local\FinanceAnalysisSystemLauncher")
$mutexAcquired = $false
$exitCode = 0

try {
    Write-Host ""
    Write-Host "财务经营分析系统 · 一键启动" -ForegroundColor Cyan
    Write-Host "================================" -ForegroundColor DarkCyan

    try {
        $mutexAcquired = $launcherMutex.WaitOne(0)
    }
    catch [System.Threading.AbandonedMutexException] {
        $mutexAcquired = $true
    }

    if (-not $mutexAcquired) {
        Write-Host "[等待] 系统正在启动，请稍候，无需重复操作……" -ForegroundColor Yellow
        try {
            $mutexAcquired = $launcherMutex.WaitOne([TimeSpan]::FromMinutes(3))
        }
        catch [System.Threading.AbandonedMutexException] {
            $mutexAcquired = $true
        }
        if (-not $mutexAcquired) {
            throw "另一个启动窗口仍在运行，请关闭旧窗口后再双击一次。"
        }
    }

    Require-Path $pgCtl "PostgreSQL 启动程序"
    Require-Path $pgIsReady "PostgreSQL 健康检查程序"
    Require-Path (Join-Path $pgData "PG_VERSION") "PostgreSQL 数据目录"
    Require-Path $dotnet ".NET 运行程序"
    Require-Path $backendProject "后端项目"
    Require-Path $databasePasswordFile "受 Windows 保护的数据库连接密钥"
    Require-Path $node "Node.js 运行程序"
    Write-Host "[环境] Node.js：$node" -ForegroundColor DarkGray
    Require-Path $proxyScript "AI 转发脚本"
    Require-Path $viteScript "前端 Vite 程序"
    New-Item -ItemType Directory -Path $logDir -Force | Out-Null

    if ((Test-TcpPort 5080) -and (Test-BackendBuildRequired)) {
        throw "后端源码比运行中的版本新。请运行重启.bat关闭旧后端并重新编译。"
    }

    if (Test-TcpPort 5433) {
        if (Test-Postgres) {
            Write-Host "[已有] 数据库已在运行" -ForegroundColor DarkGreen
        }
        else {
            if (-not (Test-PostgresServerRunning)) {
                throw "数据库主进程已退出，但 5433 端口仍被占用。请运行重启.bat，清理残留进程并重启数据库。"
            }
            Write-Host "[等待] 数据库端口已打开，PostgreSQL 可能正在恢复；等待就绪，不结束数据库进程……" -ForegroundColor Yellow
            Wait-Check "数据库恢复 127.0.0.1:5433" { Test-Postgres } 120 $pgLog
        }
    }
    else {
        Write-Host "[启动] PostgreSQL 数据库……" -ForegroundColor Cyan
        Start-Postgres
    }
    Wait-Check "数据库 127.0.0.1:5433" { Test-Postgres } 30 $pgLog

    if (Test-TcpPort 8788) {
        Write-Host "[已有] AI 转发服务已在运行" -ForegroundColor DarkGreen
    }
    else {
        Write-Host "[启动] AI 转发服务……" -ForegroundColor Cyan
        Start-LoggedProcess $node @($proxyScript) $PSScriptRoot $proxyOutLog $proxyErrLog
    }
    Wait-Check "AI 转发服务 127.0.0.1:8788" { Test-Http "http://127.0.0.1:8788/health" "ok" } 20 $proxyErrLog
    Test-Or-Warn "DeepSeek 网络链路" { Test-ProxyUpstream "http://127.0.0.1:8788/https/api.deepseek.com/models" }
    Test-Or-Warn "Kimi 网络链路" { Test-ProxyUpstream "http://127.0.0.1:8788/https/api.moonshot.cn/v1/models" }

    if (Test-TcpPort 5080) {
        Write-Host "[已有] 后端服务已在运行" -ForegroundColor DarkGreen
    }
    else {
        # Only build while the backend is stopped. A running FinanceApi process
        # locks its DLL on Windows, so rebuilding before this check makes an
        # otherwise healthy repeated launch fail with MSB3021/MSB3027.
        Ensure-BackendBuild
        Write-Host "[启动] 财务系统后端……" -ForegroundColor Cyan
        Start-LoggedProcess $dotnet @($backendDll) $backend $backendOutLog $backendErrLog
    }
    Wait-Check "后端及数据库连接 127.0.0.1:5080" { Test-Http "http://127.0.0.1:5080/api/health" '"db":"ok"' } 45 $backendErrLog

    if (Test-TcpPort 5173) {
        Write-Host "[已有] 前端服务已在运行" -ForegroundColor DarkGreen
    }
    else {
        Write-Host "[启动] 财务系统前端……" -ForegroundColor Cyan
        Start-LoggedProcess $node @($viteScript, "--host", "127.0.0.1") $frontend $viteOutLog $viteErrLog
    }
    Wait-Check "前端页面 127.0.0.1:5173" { Test-Http $frontendUrl '<div id="app"></div>' } 45 $viteErrLog

    Write-Host "================================" -ForegroundColor DarkCyan
    Write-Host "全部服务均已正常连接。" -ForegroundColor Green
    Write-Host "系统地址：$frontendUrl" -ForegroundColor Green

    if (-not $NoBrowser) {
        Start-Process -FilePath $frontendUrl | Out-Null
    }
}
catch {
    Write-Host ""
    Write-Host "启动失败：$($_.Exception.Message)" -ForegroundColor Red
    Write-Host "数据库日志：$pgLog" -ForegroundColor Yellow
    Write-Host "AI 日志：$proxyErrLog" -ForegroundColor Yellow
    Write-Host "后端日志：$backendErrLog" -ForegroundColor Yellow
    Write-Host "前端日志：$viteErrLog" -ForegroundColor Yellow
    $exitCode = 1
}
finally {
    if ($mutexAcquired) {
        $launcherMutex.ReleaseMutex()
    }
    $launcherMutex.Dispose()
}

exit $exitCode

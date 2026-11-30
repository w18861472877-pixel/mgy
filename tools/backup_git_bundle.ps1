param(
    [string]$BackupDir = "",
    [string[]]$MirrorDirs = @(),
    [int]$KeepCount = 14,
    [switch]$Force,
    [switch]$PushRemotes,
    [switch]$RegisterScheduledTask,
    [string]$TaskTime = "19:30"
)

$ErrorActionPreference = "Stop"
$utf8 = New-Object System.Text.UTF8Encoding -ArgumentList $false
[Console]::OutputEncoding = $utf8

$project = Split-Path -Parent $PSScriptRoot
$workspace = Split-Path -Parent $project
if ([string]::IsNullOrWhiteSpace($BackupDir)) {
    $BackupDir = Join-Path $workspace "git-backups"
}
$KeepCount = [Math]::Max(1, $KeepCount)

function Resolve-GitExecutable {
    $cmd = Get-Command git.exe -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $cmd) { return $cmd.Source }
    foreach ($candidate in @(
        "D:\Git\cmd\git.exe",
        (Join-Path $env:ProgramFiles "Git\cmd\git.exe"),
        (Join-Path ${env:ProgramFiles(x86)} "Git\cmd\git.exe")
    )) {
        if (-not [string]::IsNullOrWhiteSpace($candidate) -and (Test-Path -LiteralPath $candidate)) {
            return $candidate
        }
    }
    throw "未找到 git.exe，请先安装 Git 或将其加入 PATH。"
}

function Get-TextSha256([string]$Text) {
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($Text)
        return ([System.BitConverter]::ToString($sha.ComputeHash($bytes))).Replace("-", "").ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

function Invoke-Git([string]$GitExe, [string[]]$GitArgs) {
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $output = (& $GitExe @GitArgs 2>&1 | ForEach-Object { "$_" }) -join "`n"
        return [pscustomobject]@{
            ExitCode = $LASTEXITCODE
            Output   = $output.Trim()
        }
    }
    finally {
        $ErrorActionPreference = $prevEap
    }
}

function Prune-OldBundles([string]$Directory, [int]$MaxKeep) {
    $bundles = @(Get-ChildItem -LiteralPath $Directory -Filter "finance-system_*.bundle" -File -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTimeUtc -Descending)
    if ($bundles.Count -le $MaxKeep) { return }
    foreach ($old in $bundles[$MaxKeep..($bundles.Count - 1)]) {
        Remove-Item -LiteralPath $old.FullName -Force -ErrorAction SilentlyContinue
    }
}

if ($RegisterScheduledTask) {
    $taskName = "FinanceSystem-GitBundleBackup"
    $psExe = "C:\Windows\System32\WindowsPowerShell\v1.0\powershell.exe"
    $argList = @(
        "-NoLogo", "-NoProfile", "-NonInteractive", "-WindowStyle", "Hidden",
        "-ExecutionPolicy", "Bypass",
        "-File", "`"$PSCommandPath`"",
        "-BackupDir", "`"$BackupDir`"",
        "-KeepCount", "$KeepCount"
    )
    if ($MirrorDirs.Count -gt 0) {
        $joinedMirrors = ($MirrorDirs | Where-Object { -not [string]::IsNullOrWhiteSpace($_) }) -join ";"
        if (-not [string]::IsNullOrWhiteSpace($joinedMirrors)) {
            $argList += @("-MirrorDirs", "`"$joinedMirrors`"")
        }
    }
    if ($PushRemotes) { $argList += "-PushRemotes" }

    $action = New-ScheduledTaskAction -Execute $psExe -Argument ($argList -join " ") -WorkingDirectory $project
    $trigger = New-ScheduledTaskTrigger -Daily -At $TaskTime
    $settings = New-ScheduledTaskSettingsSet `
        -AllowStartIfOnBatteries `
        -DontStopIfGoingOnBatteries `
        -StartWhenAvailable `
        -ExecutionTimeLimit (New-TimeSpan -Minutes 15) `
        -MultipleInstances IgnoreNew

    Register-ScheduledTask `
        -TaskName $taskName `
        -Action $action `
        -Trigger $trigger `
        -Settings $settings `
        -Description "Daily verified Git bundle backup for 财务经营分析系统" `
        -Force | Out-Null

    Write-Host "[完成] 已注册计划任务：$taskName（每日 $TaskTime 自动备份，开机错峰补跑）" -ForegroundColor Green
    exit 0
}

$git = Resolve-GitExecutable
if (-not (Test-Path -LiteralPath (Join-Path $project ".git"))) {
    throw "未找到 Git 仓库目录：$project"
}

New-Item -ItemType Directory -Path $BackupDir -Force | Out-Null
$statePath = Join-Path $BackupDir ".last-backup-state.json"

$refsRes = Invoke-Git $git @("-C", $project, "show-ref", "--head")
if ($refsRes.ExitCode -ne 0 -or [string]::IsNullOrWhiteSpace($refsRes.Output)) {
    throw "读取 Git refs 失败：$($refsRes.Output)"
}
$headShort = (Invoke-Git $git @("-C", $project, "rev-parse", "--short", "HEAD")).Output
$headFull = (Invoke-Git $git @("-C", $project, "rev-parse", "HEAD")).Output
$refsFingerprint = Get-TextSha256 $refsRes.Output

$lastState = $null
if (Test-Path -LiteralPath $statePath) {
    try { $lastState = Get-Content -LiteralPath $statePath -Raw -Encoding UTF8 | ConvertFrom-Json }
    catch { $lastState = $null }
}

$bundlePath = $null
$skipped = $false

if (-not $Force -and $null -ne $lastState -and $lastState.refsFingerprint -eq $refsFingerprint) {
    $existingBundle = Join-Path $BackupDir ([string]$lastState.fileName)
    if (Test-Path -LiteralPath $existingBundle) {
        $verifyExisting = Invoke-Git $git @("-C", $project, "bundle", "verify", $existingBundle)
        if ($verifyExisting.ExitCode -eq 0) {
            $bundlePath = $existingBundle
            $skipped = $true
            Write-Host "[跳过] Git 提交无变化，最新备份已完好：$existingBundle" -ForegroundColor DarkGreen
        }
    }
}

if (-not $skipped) {
    $timestamp = Get-Date -Format "yyyyMMdd_HHmmss"
    $fileName = "finance-system_${timestamp}_${headShort}.bundle"
    $bundlePath = Join-Path $BackupDir $fileName
    $tmpPath = "$bundlePath.tmp"

    try {
        $createRes = Invoke-Git $git @("-C", $project, "bundle", "create", $tmpPath, "--all")
        if ($createRes.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $tmpPath)) {
            throw "git bundle create 失败：$($createRes.Output)"
        }

        $verifyRes = Invoke-Git $git @("-C", $project, "bundle", "verify", $tmpPath)
        if ($verifyRes.ExitCode -ne 0) {
            throw "git bundle verify 失败：$($verifyRes.Output)"
        }

        Move-Item -LiteralPath $tmpPath -Destination $bundlePath -Force
        $fileInfo = Get-Item -LiteralPath $bundlePath
        $fileHash = (Get-FileHash -LiteralPath $bundlePath -Algorithm SHA256).Hash.ToLowerInvariant()

        $state = [ordered]@{
            backedUpAt      = (Get-Date).ToString("yyyy-MM-dd HH:mm:ss")
            fileName        = $fileName
            sizeBytes       = $fileInfo.Length
            sha256          = $fileHash
            head            = $headFull
            headShort       = $headShort
            refsFingerprint = $refsFingerprint
            restoreHint     = "git clone `"$bundlePath`" 财务经营分析系统"
        }
        $state | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $statePath -Encoding UTF8
        Prune-OldBundles -Directory $BackupDir -MaxKeep $KeepCount

        Write-Host ("[成功] Git Bundle 备份已创建并验证：{0} ({1:N2} MB)" -f $bundlePath, ($fileInfo.Length / 1MB)) -ForegroundColor Green
    }
    catch {
        if (Test-Path -LiteralPath $tmpPath) { Remove-Item -LiteralPath $tmpPath -Force -ErrorAction SilentlyContinue }
        throw
    }
}

$resolvedMirrorDirs = @($MirrorDirs |
    ForEach-Object { $_ -split '[;,]' } |
    ForEach-Object { $_.Trim() } |
    Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
    Select-Object -Unique)

foreach ($mirrorDir in $resolvedMirrorDirs) {
    if ([string]::IsNullOrWhiteSpace($mirrorDir)) { continue }
    try {
        New-Item -ItemType Directory -Path $mirrorDir -Force | Out-Null
        $mirrorTarget = Join-Path $mirrorDir (Split-Path -Leaf $bundlePath)
        if (-not (Test-Path -LiteralPath $mirrorTarget)) {
            Copy-Item -LiteralPath $bundlePath -Destination $mirrorTarget -Force
        }
        Copy-Item -LiteralPath $statePath -Destination (Join-Path $mirrorDir ".last-backup-state.json") -Force -ErrorAction SilentlyContinue
        Prune-OldBundles -Directory $mirrorDir -MaxKeep $KeepCount
        Write-Host "[镜像] 已同步副本到：$mirrorTarget" -ForegroundColor Cyan
    }
    catch {
        Write-Host "[警告] 镜像目录同步失败（$mirrorDir）：$($_.Exception.Message)" -ForegroundColor Yellow
    }
}

if ($PushRemotes) {
    $remotesRes = Invoke-Git $git @("-C", $project, "remote")
    $remotes = @($remotesRes.Output -split "`r?`n" | ForEach-Object { $_.Trim() } | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($remotes.Count -eq 0) {
        Write-Host "[提示] 当前尚未配置 Git 远程仓库（git remote），跳过远程推送。" -ForegroundColor Yellow
    }
    else {
        foreach ($remote in $remotes) {
            try {
                $pushAll = Invoke-Git $git @("-C", $project, "push", $remote, "--all")
                if ($pushAll.ExitCode -ne 0) { throw "push --all 退出码 $($pushAll.ExitCode): $($pushAll.Output)" }
                $pushTags = Invoke-Git $git @("-C", $project, "push", $remote, "--tags")
                if ($pushTags.ExitCode -ne 0) { throw "push --tags 退出码 $($pushTags.ExitCode): $($pushTags.Output)" }
                Write-Host "[远程] 已同步到远程仓库：$remote" -ForegroundColor Green
            }
            catch {
                Write-Host "[警告] 推送远程仓库 $remote 失败：$($_.Exception.Message)" -ForegroundColor Yellow
            }
        }
    }
}

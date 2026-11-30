param(
  [switch]$SkipBuild,
  [switch]$Integration,
  [switch]$ConfirmMutations,
  [switch]$LiveModel,
  [switch]$AllowRemote
)

$ErrorActionPreference = 'Stop'
if ($Integration -and -not $ConfirmMutations) {
  throw 'Integration tests create sessions and temporary records. Re-run with -Integration -ConfirmMutations.'
}
if ($LiveModel -and -not $Integration) {
  throw '-LiveModel can only be used together with -Integration -ConfirmMutations.'
}
if ($AllowRemote -and -not $Integration) {
  throw '-AllowRemote is only valid for integration tests.'
}

$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$workspace = Split-Path -Parent $root
$dotnet = Join-Path $workspace '.dotnet\dotnet.exe'
if (-not (Test-Path -LiteralPath $dotnet)) {
  $dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source)
}
$node = $null
if (-not [string]::IsNullOrWhiteSpace($env:FINANCE_NODE_EXE) -and (Test-Path -LiteralPath $env:FINANCE_NODE_EXE)) {
  $node = $env:FINANCE_NODE_EXE
}
if (-not $node) {
  foreach ($candidate in @((Join-Path $env:ProgramFiles 'nodejs\node.exe'), (Join-Path ${env:ProgramFiles(x86)} 'nodejs\node.exe'))) {
    if (-not [string]::IsNullOrWhiteSpace($candidate) -and (Test-Path -LiteralPath $candidate)) { $node = $candidate; break }
  }
}
if (-not $node) {
  $toolsDir = Join-Path $workspace '.tools'
  if (Test-Path -LiteralPath $toolsDir) {
    $node = Get-ChildItem -LiteralPath $toolsDir -Directory -Filter 'node-*' -ErrorAction SilentlyContinue |
      Sort-Object {
        if ($_.Name -match 'v?(\d+)\.(\d+)\.(\d+)') { [version]("$($Matches[1]).$($Matches[2]).$($Matches[3])") }
        else { [version]'0.0.0' }
      } -Descending |
      ForEach-Object { Join-Path $_.FullName 'node.exe' } |
      Where-Object { Test-Path -LiteralPath $_ } |
      Select-Object -First 1
  }
}
if (-not $node) {
  $pathNodes = @(Get-Command node.exe -All -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -Unique)
  $node = ($pathNodes | Where-Object { $_ -notmatch '[\\/]\.workbuddy[\\/]|[\\/]\.cache[\\/]' } | Select-Object -First 1)
  if (-not $node) { $node = ($pathNodes | Select-Object -First 1) }
}
if (-not (Test-Path -LiteralPath $dotnet)) { throw "dotnet was not found: $dotnet" }
if (-not (Test-Path -LiteralPath $node)) { throw "Node.js was not found: $node" }

$artifactRoot = Join-Path $root ("tests\.artifacts\run-" + [Guid]::NewGuid().ToString('N'))
$backendArtifact = Join-Path $artifactRoot 'backend'
$frontendArtifact = Join-Path $artifactRoot 'frontend'
$managedEnvironment = @(
  'FINANCE_TEST_MODE',
  'FINANCE_TEST_CONFIRM_MUTATIONS',
  'FINANCE_TEST_LIVE_MODEL',
  'FINANCE_TEST_ALLOW_REMOTE'
)
$previousEnvironment = @{}
foreach ($name in $managedEnvironment) {
  $previousEnvironment[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
}

try {
  $env:FINANCE_TEST_MODE = if ($Integration) { 'integration' } else { 'read-only' }
  $env:FINANCE_TEST_CONFIRM_MUTATIONS = if ($Integration) { 'YES' } else { $null }
  $env:FINANCE_TEST_LIVE_MODEL = if ($LiveModel) { 'YES' } else { $null }
  $env:FINANCE_TEST_ALLOW_REMOTE = if ($AllowRemote) { 'YES' } else { $null }

  Write-Host "=== Test mode: $($env:FINANCE_TEST_MODE) ==="
  if ($Integration -and -not $LiveModel) {
    Write-Host 'Live model calls are disabled; model-cost tests will be skipped.'
  }

  if (-not $SkipBuild) {
    Write-Host '=== Backend build ==='
    & $dotnet build (Join-Path $root 'backend\FinanceApi.csproj') -c Debug --no-restore -o $backendArtifact
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    Write-Host '=== Frontend production build ==='
    Push-Location (Join-Path $root 'frontend')
    try {
      & $node (Join-Path $root 'frontend\node_modules\vite\bin\vite.js') build --outDir $frontendArtifact --emptyOutDir
      if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    finally { Pop-Location }
  }

  Write-Host '=== API and critical-flow smoke tests ==='
  & $node (Join-Path $PSScriptRoot 'run-smoke-tests.mjs')
  exit $LASTEXITCODE
}
finally {
  foreach ($name in $managedEnvironment) {
    [Environment]::SetEnvironmentVariable($name, $previousEnvironment[$name], 'Process')
  }
  if (-not $SkipBuild) {
    $full = [IO.Path]::GetFullPath($artifactRoot)
    if (-not $full.StartsWith($root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
      throw "Refusing to clean a path outside the workspace: $full"
    }
    if (Test-Path -LiteralPath $full) { Remove-Item -LiteralPath $full -Recurse -Force }
    $artifactParent = Split-Path $artifactRoot -Parent
    if ((Test-Path -LiteralPath $artifactParent) -and -not (Get-ChildItem -LiteralPath $artifactParent -Force | Select-Object -First 1)) {
      Remove-Item -LiteralPath $artifactParent -Force
    }
  }
}

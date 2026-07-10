param(
  [switch]$SkipBuild
)

$ErrorActionPreference = 'Stop'
$root = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source)
if (-not $dotnet) { $dotnet = 'D:\mgy\.dotnet\dotnet.exe' }
$node = (Get-Command node -ErrorAction SilentlyContinue | Select-Object -First 1 -ExpandProperty Source)
if (-not $node) { $node = 'C:\Users\Administrator\.workbuddy\binaries\node\versions\22.22.2\node.exe' }
if (-not (Test-Path -LiteralPath $dotnet)) { throw "dotnet was not found: $dotnet" }
if (-not (Test-Path -LiteralPath $node)) { throw "Node.js was not found: $node" }

$artifact = Join-Path $root 'tests\.artifacts\backend'
$dist = Join-Path $root 'frontend\dist'

try {
  if (-not $SkipBuild) {
    Write-Host '=== Backend build ==='
    & $dotnet build (Join-Path $root 'backend\FinanceApi.csproj') -c Debug --no-restore -o $artifact
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

    Write-Host '=== Frontend production build ==='
    Push-Location (Join-Path $root 'frontend')
    try {
      & $node (Join-Path $root 'frontend\node_modules\vite\bin\vite.js') build
      if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    }
    finally { Pop-Location }
  }

  Write-Host '=== API and critical-flow smoke tests ==='
  & $node (Join-Path $PSScriptRoot 'run-smoke-tests.mjs')
  exit $LASTEXITCODE
}
finally {
  foreach ($path in @($artifact, $dist)) {
    $full = [IO.Path]::GetFullPath($path)
    if (-not $full.StartsWith($root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
      throw "Refusing to clean a path outside the workspace: $full"
    }
    if (Test-Path -LiteralPath $full) { Remove-Item -LiteralPath $full -Recurse -Force }
  }
  $artifactParent = Split-Path $artifact -Parent
  if ((Test-Path -LiteralPath $artifactParent) -and -not (Get-ChildItem -LiteralPath $artifactParent -Force | Select-Object -First 1)) {
    Remove-Item -LiteralPath $artifactParent -Force
  }
}

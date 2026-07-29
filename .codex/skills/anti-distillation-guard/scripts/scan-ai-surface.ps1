[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$ProjectRoot = "."
)

$ErrorActionPreference = "Stop"
$root = (Resolve-Path -LiteralPath $ProjectRoot).Path
$rootPrefixLength = $root.TrimEnd("\").Length
$extensions = @(".cs", ".json", ".js", ".ts", ".vue", ".yml", ".yaml", ".sql", ".ps1")
$ignoredDirectories = @(
    ".git", ".codex", ".deploy", "node_modules", "bin", "obj", "dist",
    "coverage", "tests", "test", "fixtures"
)

function Get-RelativePath([string]$Path) {
    return $Path.Substring($rootPrefixLength).TrimStart("\").Replace("\", "/")
}

function Protect-Evidence([string]$Line) {
    $protected = $Line
    $protected = $protected -replace '(?i)(Bearer\s+)[A-Za-z0-9._~+/-]+=*', '$1<redacted>'
    $protected = $protected -replace '(?i)(Password\s*=\s*)[^;''"\s]+', '$1<redacted>'
    $protected = $protected -replace '(?i)(sk-[A-Za-z0-9_-]{6})[A-Za-z0-9_-]+', '$1<redacted>'
    return $protected.Trim()
}

$files = @(Get-ChildItem -LiteralPath $root -Recurse -File | Where-Object {
    if ($extensions -notcontains $_.Extension.ToLowerInvariant()) {
        return $false
    }
    $segments = (Get-RelativePath $_.FullName).Split("/")
    return -not @($segments | Where-Object { $ignoredDirectories -contains $_.ToLowerInvariant() }).Count
})

function Find-SurfaceMatch([string]$Pattern) {
    $items = New-Object System.Collections.Generic.List[object]
    foreach ($file in $files) {
        $matches = @(Select-String -LiteralPath $file.FullName -Pattern $Pattern -AllMatches)
        foreach ($match in $matches) {
            [void]$items.Add([pscustomobject]@{
                file = Get-RelativePath $file.FullName
                line = $match.LineNumber
                evidence = Protect-Evidence $match.Line
            })
        }
    }
    return @($items.ToArray())
}

$allFindings = New-Object System.Collections.Generic.List[object]
$passes = New-Object System.Collections.Generic.List[object]

function Add-Finding(
    [string]$Severity,
    [string]$Check,
    [string]$Message,
    [string]$File,
    [int]$Line,
    [string]$Evidence
) {
    [void]$script:allFindings.Add([pscustomobject]@{
        severity = $Severity
        check = $Check
        file = $File
        line = $Line
        message = $Message
        evidence = Protect-Evidence $Evidence
    })
}

function Add-Pass([string]$Check, [string]$Message, [string]$Evidence) {
    [void]$script:passes.Add([pscustomobject]@{
        check = $Check
        message = $Message
        evidence = $Evidence
    })
}

$rawChecks = @(
    [pscustomobject]@{
        Id = "client_asserted_identity"
        Severity = "P0"
        Pattern = 'Headers\["X-(User|Role)"\]'
        Message = "Client-controlled identity or role header is read by production code"
    },
    [pscustomobject]@{
        Id = "plaintext_password_query"
        Severity = "P0"
        Pattern = 'WHERE[^"\r\n]*password\s*=\s*@Password'
        Message = "Password appears to be compared directly in SQL"
    },
    [pscustomobject]@{
        Id = "reasoning_stream"
        Severity = "P0"
        Pattern = 'send\s*\(\s*new\s*\{\s*reasoning\s*='
        Message = "Provider reasoning appears to be sent to clients"
    },
    [pscustomobject]@{
        Id = "open_cors_origin"
        Severity = "P1"
        Pattern = 'AllowAnyOrigin\(\)'
        Message = "Production code allows any CORS origin"
    },
    [pscustomobject]@{
        Id = "raw_context_response"
        Severity = "P1"
        Pattern = 'context\s*=\s*ctx'
        Message = "Internal assembled context may be returned to clients"
    }
)

foreach ($check in $rawChecks) {
    foreach ($match in @(Find-SurfaceMatch $check.Pattern)) {
        Add-Finding $check.Severity $check.Id $check.Message $match.file $match.line $match.evidence
    }
}

$sourceText = ($files | ForEach-Object {
    Get-Content -LiteralPath $_.FullName -Raw
}) -join "`n"

$aiEndpoints = @(Find-SurfaceMatch 'Map(?:Post|Get)\s*\(\s*"/api/ai(?:/[^"]*)?"')
$conversationEndpoints = @($aiEndpoints | Where-Object { $_.evidence -match '/api/ai/conversations' })
$modelTools = @(Find-SurfaceMatch 'AIFunctionFactory\.Create|type\s*=\s*"function"')
$modelKeyReferences = @(Find-SurfaceMatch 'api_key|ApiKey')

if ($aiEndpoints.Count -gt 0) {
    if ($sourceText -match 'UseServerSessionAuthentication\s*\(') {
        Add-Pass "server_identity" "Server-verifiable authentication middleware is present" "UseServerSessionAuthentication"
    } else {
        Add-Finding "P0" "missing_server_identity" "AI endpoints exist without detected server-session authentication middleware" "(project)" 0 "No UseServerSessionAuthentication call found"
    }

    if ($sourceText -match 'AddRateLimiter\s*\(' -and $sourceText -match 'UseRateLimiter\s*\(') {
        Add-Pass "ai_rate_limit" "Server-side rate limiter registration and middleware are present" "AddRateLimiter + UseRateLimiter"
    } else {
        Add-Finding "P1" "missing_ai_rate_limit" "AI endpoints exist without a complete detected server-side rate limiter" "(project)" 0 "Expected AddRateLimiter and UseRateLimiter"
    }

    if ($sourceText -match 'AiConcurrencyLimit' -and
        $sourceText -match 'AI_CONCURRENCY_LIMITED' -and
        $sourceText -match 'ConcurrentDictionary<int,\s*int>') {
        Add-Pass "ai_concurrency_limit" "Per-user AI concurrency control and stable rejection code are present" "AiConcurrencyLimit + AI_CONCURRENCY_LIMITED"
    } else {
        Add-Finding "P1" "missing_ai_concurrency_limit" "AI endpoints exist without a detected per-user concurrency cap and stable rejection code" "(project)" 0 "Expected AiConcurrencyLimit and AI_CONCURRENCY_LIMITED"
    }

    if ($sourceText -match 'AiAbuseGuard' -and $sourceText -match 'ai_security_event') {
        Add-Pass "ai_abuse_audit" "AI abuse decisions are written to a dedicated security event surface" "AiAbuseGuard + ai_security_event"
    } else {
        Add-Finding "P1" "missing_ai_abuse_audit" "AI endpoints exist without detected privacy-conscious abuse decision telemetry" "(project)" 0 "Expected AiAbuseGuard and ai_security_event"
    }
}

if ($conversationEndpoints.Count -gt 0) {
    if ($sourceText -match 'owner_user_id' -and $sourceText -match '\bdata_scope\b') {
        Add-Pass "conversation_ownership" "Conversation ownership and data-scope fields are present" "owner_user_id + data_scope"
    } else {
        Add-Finding "P0" "missing_conversation_ownership" "Conversation endpoints exist without detected owner and scope fields" "(project)" 0 "Expected owner_user_id and data_scope"
    }
}

if ($modelKeyReferences.Count -gt 0) {
    if ($sourceText -match 'ModelKeyProtector') {
        Add-Pass "model_key_protection" "A dedicated model-key protection boundary is present" "ModelKeyProtector"
    } else {
        Add-Finding "P0" "missing_model_key_protection" "Model-key references exist without a detected protection component" "(project)" 0 "Expected ModelKeyProtector"
    }
}

if ($sourceText -match 'AllowAnyOrigin\(\)') {
    # The exact occurrences are already listed by the raw check.
} elseif ($sourceText -match 'WithOrigins\s*\(') {
    Add-Pass "restricted_cors" "Explicit CORS origins are configured" "WithOrigins"
} elseif ($aiEndpoints.Count -gt 0) {
    Add-Finding "P1" "cors_origin_not_detected" "AI endpoints exist but no explicit CORS origin policy was detected" "(project)" 0 "Expected WithOrigins"
}

$releaseBlockers = @($allFindings | Where-Object { $_.severity -eq "P0" } |
    Sort-Object file, line, check)
$reviewFindings = @($allFindings | Where-Object { $_.severity -ne "P0" } |
    Sort-Object severity, file, line, check)

$result = [ordered]@{
    projectRoot = $root
    filesScanned = $files.Count
    releaseBlockerCount = $releaseBlockers.Count
    findingCount = $reviewFindings.Count
    passCount = $passes.Count
    note = "Static evidence only. Confirm findings in source; inventory entries are not vulnerabilities and counts are not a security score."
    releaseBlockers = $releaseBlockers
    findings = $reviewFindings
    inventory = [ordered]@{
        aiEndpoints = $aiEndpoints
        modelToolRegistrations = $modelTools
        modelKeyReferenceCount = $modelKeyReferences.Count
    }
    passes = @($passes | Sort-Object check)
}

$result | ConvertTo-Json -Depth 8

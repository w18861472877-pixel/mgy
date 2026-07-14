[CmdletBinding()]
param(
    [Parameter(Mandatory = $false)]
    [string]$ProjectRoot = "."
)

$ErrorActionPreference = "Stop"
$root = (Resolve-Path -LiteralPath $ProjectRoot).Path
$extensions = @(".cs", ".json", ".js", ".ts", ".vue", ".yml", ".yaml")
$ignoredSegments = @("\.git\", "\node_modules\", "\bin\", "\obj\", "\dist\")

$files = Get-ChildItem -LiteralPath $root -Recurse -File | Where-Object {
    $fullName = $_.FullName
    $extensions -contains $_.Extension.ToLowerInvariant() -and
    -not ($ignoredSegments | Where-Object { $fullName.Contains($_) })
}

$checks = @(
    [pscustomobject]@{ Id = "client_asserted_identity"; Severity = "P0"; Pattern = 'Headers\["X-(User|Role)"\]'; Message = "Client-controlled identity or role header detected" },
    [pscustomobject]@{ Id = "plaintext_password_query"; Severity = "P0"; Pattern = 'WHERE[^"\r\n]*password\s*=\s*@Password'; Message = "Password appears to be compared directly in SQL" },
    [pscustomobject]@{ Id = "public_ai_endpoint"; Severity = "P0"; Pattern = 'Map(Post|Get)\("/api/ai/'; Message = "AI endpoint requires authentication and quota review" },
    [pscustomobject]@{ Id = "reasoning_stream"; Severity = "P0"; Pattern = 'send\s*\(\s*new\s*\{\s*reasoning\s*='; Message = "Provider reasoning appears to be sent to clients" },
    [pscustomobject]@{ Id = "open_cors"; Severity = "P1"; Pattern = 'AllowAnyOrigin\(\)|AllowAnyHeader\(\)|AllowAnyMethod\(\)'; Message = "Open CORS setting detected" },
    [pscustomobject]@{ Id = "raw_context_response"; Severity = "P1"; Pattern = 'context\s*=\s*ctx'; Message = "Internal assembled context may be returned to clients" },
    [pscustomobject]@{ Id = "model_key_storage"; Severity = "P1"; Pattern = 'api_key\s+text|ApiKey'; Message = "Model key handling requires secret-storage and log review" },
    [pscustomobject]@{ Id = "conversation_endpoint"; Severity = "P1"; Pattern = 'Map(Get|Post|Delete)\("/api/ai/conversations'; Message = "Conversation endpoint requires ownership and tenant review" },
    [pscustomobject]@{ Id = "model_tool"; Severity = "P1"; Pattern = 'AIFunctionFactory\.Create|type\s*=\s*"function"'; Message = "Model tool requires authorization, budget, and output review" }
)

$findings = foreach ($check in $checks) {
    foreach ($file in $files) {
        $matches = Select-String -LiteralPath $file.FullName -Pattern $check.Pattern -AllMatches
        foreach ($match in $matches) {
            [pscustomobject]@{
                severity = $check.Severity
                check = $check.Id
                file = $file.FullName.Substring($root.TrimEnd("\").Length).TrimStart("\").Replace("\", "/")
                line = $match.LineNumber
                message = $check.Message
                evidence = $match.Line.Trim()
            }
        }
    }
}

$result = [ordered]@{
    projectRoot = $root
    filesScanned = $files.Count
    findingCount = @($findings).Count
    note = "Static indicators only. Confirm each finding in context; absence is not proof of protection."
    findings = @($findings | Sort-Object severity, file, line, check)
}

$result | ConvertTo-Json -Depth 6

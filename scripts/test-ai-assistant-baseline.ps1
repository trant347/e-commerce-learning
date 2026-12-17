$ErrorActionPreference = "Stop"
$project = Join-Path $PSScriptRoot "AiAssistantVerificationRunner"
$pin = "a" * 40
$scratch = Join-Path ([System.IO.Path]::GetTempPath()) "ai-compare-$([Guid]::NewGuid().ToString('N'))"
$baselinePath = Join-Path $scratch "baseline.json"
$candidatePath = Join-Path $scratch "candidate.json"

function New-Report([string]$Commit) {
    $services = @("ai-assistant-service", "authentication-service", "calendar-service", "product-service")
    $checks = @($services | ForEach-Object { "readiness $_" }) +
        @("anonymous chat is rejected", "fresh test account", "authenticated chat",
            "request correlation", "chat outcome", "MCP tool discovery")
    $logs = @{}
    foreach ($service in $services) { $logs[$service] = "logs/$service.log" }
    return @{
        reportVersion = 2; result = "pass"; exitCode = 0; gitCommit = $Commit; gitDirty = $false
        stack = @{
            categoryMode = "legacy"; chatProvider = "Ollama"; chatModel = "qwen3.5:9b"
            semanticProvider = "ChatModel"; onDemandSearch = $false
            settingsSha256 = ("2" * 64); customJevEndpoint = $false
        }
        comparisonInputs = @{
            scenarioVersion = 1; scenarioSha256 = ("a" * 64); allowlistSha256 = ("b" * 64)
            scenarioIds = @("search", "catalog-only"); modeSkippedScenarioIds = @("catalog-only")
            latencyScale = 10; readyTimeoutSeconds = 300; buildChecked = $true
        }
        tier1 = @($checks | ForEach-Object { @{ name = $_; passed = $true } })
        scenarios = @(
            @{ id = "search"; status = "passed"; repeats = 3; passes = 2; passThreshold = 0.66
                attempts = @(@{ passed = $true }, @{ passed = $false }, @{ passed = $true }) },
            @{ id = "catalog-only"; status = "skipped"; repeats = 3; passes = 0; passThreshold = 0.66; attempts = @() }
        )
        logFiles = $logs; logErrors = @(); logReadFailures = @()
    }
}

function Set-SearchFailure($Report) {
    $Report.result = "fail"
    $Report.exitCode = 1
    $Report.scenarios[0].status = "failed"
    $Report.scenarios[0].passes = 1
    $Report.scenarios[0].attempts[2].passed = $false
}

function Assert-Comparison([string]$Name, [int]$ExitCode, [string]$Result, [scriptblock]$Arrange, [scriptblock]$Assert, [switch]$AllowFailures) {
    $baseline = New-Report $pin
    $candidate = New-Report ("b" * 40)
    if ($Arrange) { & $Arrange $baseline $candidate }
    ConvertTo-Json -InputObject $baseline -Depth 15 | Set-Content -LiteralPath $baselinePath -Encoding UTF8
    ConvertTo-Json -InputObject $candidate -Depth 15 | Set-Content -LiteralPath $candidatePath -Encoding UTF8
    $compareArgs = @("compare", $baselinePath, $candidatePath, $pin)
    if ($AllowFailures) { $compareArgs += "--allow-baseline-failures" }
    $json = & dotnet run --no-build --project $project -- @compareArgs
    $actualExit = $LASTEXITCODE
    $actual = $json | ConvertFrom-Json
    if ($actualExit -ne $ExitCode -or $actual.exitCode -ne $ExitCode -or $actual.result -ne $Result -or
        ($Assert -and -not (& $Assert $actual))) {
        throw "${Name}: expected $Result/$ExitCode, got process exit $actualExit and $json"
    }
    Write-Output "${Name}: $Result ($actualExit)"
}

& dotnet build $project --nologo --verbosity quiet
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
New-Item -ItemType Directory -Path $scratch | Out-Null
try {
    Assert-Comparison "Match with model noise and a mode skip" 0 "pass" -Assert {
        param($output) $output.coverage.candidate.skipped -contains "catalog-only"
    }
    Assert-Comparison "Deliberate new regression" 1 "regression" {
        param($baseline, $candidate) Set-SearchFailure $candidate
    } {
        param($output) $output.changes[0].status -eq "new-regression"
    }
    Assert-Comparison "Known failure still fails" 1 "fail" {
        param($baseline, $candidate) Set-SearchFailure $baseline; Set-SearchFailure $candidate
    } {
        param($output) $output.changes[0].status -eq "existing-failure"
    } -AllowFailures
    Assert-Comparison "Known failure fixed" 0 "pass" {
        param($baseline) Set-SearchFailure $baseline
    } {
        param($output) $output.changes[0].status -eq "fixed"
    } -AllowFailures
    Assert-Comparison "Unapproved failed baseline" 2 "incomparable" {
        param($baseline) Set-SearchFailure $baseline
    }
    Assert-Comparison "Different routing" 2 "incomparable" {
        param($baseline, $candidate) $candidate.stack.onDemandSearch = $true
    } {
        param($output) $output.reasons -contains "eager/on-demand routing differs"
    }
    Assert-Comparison "Different Ollama CPU-only mode" 2 "incomparable" {
        param($baseline, $candidate) $candidate.comparisonInputs.ollamaCpu = $true
    }
    Assert-Comparison "Different scenario manifest with the same version and IDs" 2 "incomparable" {
        param($baseline, $candidate) $candidate.comparisonInputs.scenarioSha256 = "c" * 64
    }
    Assert-Comparison "Different scenario threshold" 2 "incomparable" {
        param($baseline, $candidate) $candidate.scenarios[0].passThreshold = 0.5
    }
    Assert-Comparison "Different model or policy settings" 2 "incomparable" {
        param($baseline, $candidate)
        $candidate.stack.chatModel = "other-model"
        $candidate.stack.settingsSha256 = "3" * 64
    } {
        param($output) ($output.reasons -contains "chat provider or model differs") -and
            ($output.reasons -contains "chat or Jev settings differ")
    }
    Assert-Comparison "Wrong pinned commit" 2 "incomparable" {
        param($baseline) $baseline.gitCommit = "c" * 40
    }
    Assert-Comparison "Dirty baseline" 2 "incomparable" {
        param($baseline) $baseline.gitDirty = $true
    }
    Assert-Comparison "Filtered coverage" 2 "incomparable" {
        param($baseline, $candidate)
        $candidate.comparisonInputs.scenarioFilter = @("search")
        $candidate.scenarios = @($candidate.scenarios[0])
    } {
        param($output) $output.coverage.candidate.filtered -contains "catalog-only"
    }
    Assert-Comparison "Missing coverage is not a pass" 2 "incomparable" {
        param($baseline, $candidate) $candidate.scenarios = @()
    } {
        param($output) $output.coverage.candidate.missing -contains "search"
    }
    Assert-Comparison "Smoke regression with missing Tier 2 coverage" 1 "regression" {
        param($baseline, $candidate)
        $candidate.tier1[0].passed = $false
        $candidate.tier1 = @($candidate.tier1[0..3])
        $candidate.scenarios = @()
        $candidate.result = "fail"; $candidate.exitCode = 1
    } {
        param($output) ($output.coverage.candidate.missing -contains "search") -and
            $output.changes[0].id -eq "readiness ai-assistant-service"
    }
    Assert-Comparison "Log read failure is not a pass" 2 "incomparable" {
        param($baseline, $candidate) $candidate.logReadFailures = @("ai-assistant-service")
    } {
        param($output) $output.coverage.candidate.missingLogs -contains "ai-assistant-service"
    }
    Assert-Comparison "Same log and an additional occurrence" 1 "regression" {
        param($baseline, $candidate)
        $log = @{ service = "ai-assistant-service"; line = "error" }
        $baseline.logErrors = @($log)
        $candidate.logErrors = @($log, $log)
        $baseline.result = $candidate.result = "fail"
        $baseline.exitCode = $candidate.exitCode = 1
    } {
        param($output) $output.logs[0].new -eq 1 -and $output.logs[0].existing -eq 1
    } -AllowFailures
    Assert-Comparison "Blocked run, even with a standalone failure" 2 "blocked" {
        param($baseline, $candidate)
        Set-SearchFailure $candidate
        $candidate.blockedReason = "Synthetic spend block"
    }
    Assert-Comparison "Legacy report" 2 "incomparable" {
        param($baseline) $baseline.Remove("reportVersion")
    }
}
finally {
    foreach ($path in @($baselinePath, $candidatePath)) {
        if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
    }
    Remove-Item -LiteralPath $scratch
}

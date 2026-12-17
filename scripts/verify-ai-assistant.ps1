<#
.SYNOPSIS
Live verification of ai-assistant-service in a disposable Docker Compose stack.

.DESCRIPTION
Acquires a machine-wide lock, builds verification-only images, starts a fresh
Compose project, creates synthetic test accounts, runs the Tier 1
smoke checks and the Tier 2 scenarios in evaluation/assistant/, captures the
service logs for the run window and writes report.json + summary.md under
.verification/ai-assistant/<run id>/. Removes the project and its volumes on exit.

Exit codes: 0 = pass, 1 = verification failure, 2 = blocked (environment, lock,
missing key or spend cap).

.EXAMPLE
powershell -ExecutionPolicy Bypass -File scripts\verify-ai-assistant.ps1
.EXAMPLE
powershell -ExecutionPolicy Bypass -File scripts\verify-ai-assistant.ps1 -Model Ollama -Scenario category-search-returns-real-providers -Repeats 1
#>
[CmdletBinding()]
param(
    [ValidateSet("OpenRouter", "Ollama")]
    [string]$Model = "Ollama",
    [ValidateSet("", "legacy", "catalog-llm", "hybrid")]
    [string]$CategoryMode = "",
    [string]$EnvFile = "",
    [double]$MaxSpendUsd = 0.5,
    [int]$Repeats = 0,
    [string[]]$Scenario = @(),
    [switch]$SkipBuild,
    [int]$LockTimeoutMinutes = 30,
    [int]$ReadyTimeoutSeconds = 300,
    [string]$SourceRoot = "",
    [switch]$BrowserSmoke,
    [switch]$OllamaCpu,
    [string]$SafeReportPath = ""
)

$ErrorActionPreference = "Stop"
$toolRoot = Split-Path -Parent $PSScriptRoot
$root = $toolRoot
$project = "taskmaster-ai-verify-$([Guid]::NewGuid().ToString('N'))"
$services = [ordered]@{
    "ai-assistant-service"   = @{ Image = "taskmaster-ai-verify-assistant"; Dir = "ai-assistant-service"; Sources = @("ai-assistant-service"); Args = @(".") }
    "product-service"        = @{ Image = "taskmaster-ai-verify-product"; Dir = "product-service"; Sources = @("product-service"); Args = @("--build-arg", "version=0.0.1-SNAPSHOT", ".") }
    "calendar-service"       = @{ Image = "taskmaster-ai-verify-calendar"; Dir = "calendar-service"; Sources = @("calendar-service", "payment-contracts"); Args = @("--build-arg", "version=0.0.1-SNAPSHOT", "-f", "Dockerfile", "..") }
    "authentication-service" = @{ Image = "taskmaster-ai-verify-auth"; Dir = "authorization-service"; Sources = @("authorization-service"); Args = @("--build-arg", "version=0.0.1-SNAPSHOT", ".") }
}

function Write-Step([string]$Message) { Write-Host "[verify] $Message" }

# Windows PowerShell turns redirected native stderr into errors; classify by exit code instead.
function Invoke-Native([string]$File, [string[]]$Arguments, [switch]$Quiet) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    $PSNativeCommandUseErrorActionPreference = $false
    try {
        $output = & $File @Arguments 2>&1 | ForEach-Object { "$_" }
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previous
    }
    if (-not $Quiet -and -not $BrowserSmoke -and $code -ne 0) {
        $output | Select-Object -Last 40 | ForEach-Object { Write-Host "  $_" }
    }
    return @{ Code = $code; Output = @($output) }
}

function Read-EnvFile([string]$Path) {
    $values = @{}
    foreach ($line in Get-Content -LiteralPath $Path) {
        if ($line -match '^\s*([A-Za-z_][A-Za-z0-9_]*)\s*=(.*)$') {
            $values[$Matches[1]] = $Matches[2].Trim().Trim('"').Trim("'")
        }
    }
    return $values
}

function Get-SourceHash([string[]]$Directories) {
    $hashes = foreach ($directory in $Directories) {
        $tree = Invoke-Native "git" @("-C", $root, "rev-parse", "HEAD:$directory") -Quiet
        if ($tree.Code -ne 0) { throw "Could not read the Git tree for $directory." }
        $tree.Output[0]
    }
    $status = Invoke-Native "git" (@("-C", $root, "status", "--porcelain", "--") + $Directories) -Quiet
    if ($status.Code -ne 0) { throw "Could not read service source status." }
    return @{ Hash = ($hashes -join "+"); Dirty = (@($status.Output | Where-Object { $_ }).Count -gt 0) }
}

function Build-Images {
    foreach ($name in $services.Keys) {
        $service = $services[$name]
        $source = Get-SourceHash $service.Sources
        # Windows PowerShell strips embedded quotes from native arguments, so read labels as JSON.
        $inspect = Invoke-Native "docker" @("image", "inspect", "--format", '{{json .Config.Labels}}', $service.Image) -Quiet
        $current = ""
        if ($inspect.Code -eq 0) {
            $labels = ($inspect.Output | Select-Object -First 1) | ConvertFrom-Json
            if ($labels -and $labels.'taskmaster.source') { $current = $labels.'taskmaster.source' }
        }
        if (-not $source.Dirty -and $current -eq $source.Hash) {
            Write-Step "$name image is current ($($service.Image))"
            continue
        }
        $reason = if ($inspect.Code -ne 0) { "image missing" } elseif ($source.Dirty) { "uncommitted changes" } elseif ($current) { "sources changed" } else { "image not built by this script" }
        Write-Step "building $name ($reason)"
        $labelValue = if ($source.Dirty) { "$($source.Hash)-dirty" } else { $source.Hash }
        $arguments = @("build", "-t", $service.Image, "--label", "taskmaster.source=$labelValue") + $service.Args
        Push-Location (Join-Path $root $service.Dir)
        try { $result = Invoke-Native "docker" $arguments }
        finally { Pop-Location }
        if ($result.Code -ne 0) {
            $script:buildFailed = $true
            throw "docker build for $name failed (exit $($result.Code)); fix the build and rerun."
        }
    }
}

$originalEnvironment = @{}
function Set-VerificationEnv([string]$Name, [string]$Value) {
    if (-not $originalEnvironment.ContainsKey($Name)) {
        $originalEnvironment[$Name] = [Environment]::GetEnvironmentVariable($Name, "Process")
    }
    [Environment]::SetEnvironmentVariable($Name, $Value, "Process")
}

function Get-ServiceContainer([string]$Name) {
    $result = Invoke-Native "docker" ($compose + @("ps", "--all", "--quiet", "--no-trunc", $Name)) -Quiet
    $ids = @($result.Output | Where-Object { $_ -match '^[0-9a-f]{64}$' })
    if ($result.Code -ne 0 -or $ids.Count -ne 1) { throw "Expected one container for $Name in $project." }
    return $ids[0]
}

function Wait-Init([string]$Name, [int]$Seconds) {
    $id = Get-ServiceContainer $Name
    $deadline = (Get-Date).AddSeconds($Seconds)
    do {
        $result = Invoke-Native "docker" @("container", "inspect", "--format", "{{json .State}}", $id) -Quiet
        if ($result.Code -ne 0) { throw "Could not inspect $Name in $project." }
        $state = $result.Output | ConvertFrom-Json
        if ($state.Status -eq "exited") {
            if ($state.ExitCode -ne 0) { throw "$Name exited $($state.ExitCode) in $project." }
            return
        }
        Start-Sleep -Seconds 2
    } while ((Get-Date) -lt $deadline)
    throw "$Name did not finish within $Seconds seconds in $project."
}

function Invoke-BrowserSmoke {
    $result = Invoke-Native "docker" ($compose + @("up", "-d", "--no-build", "--no-deps", "frontend"))
    if ($result.Code -ne 0) { throw "Could not start the isolated frontend." }
    $port = Invoke-Native "docker" ($compose + @("port", "frontend", "3000")) -Quiet
    if ($port.Code -ne 0 -or $port.Output.Count -ne 1 -or $port.Output[0] -notmatch '^127\.0\.0\.1:\d+$') {
        throw "The isolated frontend must have one loopback port."
    }
    Set-VerificationEnv "AI_LIVE_FRONTEND_URL" "http://$($port.Output[0])"
    $diagnostics.browserStage = "playwright-start"
    $npm = if ($env:OS -eq "Windows_NT") { "npm.cmd" } else { "npm" }
    $result = Invoke-Native -File $npm -Arguments @("--prefix", (Join-Path $toolRoot "e2e"), "run", "test:live-ai") -Quiet
    foreach ($line in $result.Output) {
        if ($line -cmatch '^\[live-ai\] stage=(frontend-ready|register|authenticate|load-ui|submit-chat|validate-response|render-response|passed)$') {
            $diagnostics.browserStage = $Matches[1]
            Write-Host $line
        } elseif ($line -cmatch '^\[live-ai\] chat-http=([1-5]\d{2})$') {
            $diagnostics.browserHttp = [int]$Matches[1]
            Write-Host $line
        }
    }
    return $result.Code
}

$diagnostics = [ordered]@{
    phase = "preflight"
    apiExit = $null
    tier1Passed = $null
    tier1Failed = $null
    scenarios = @()
    unexpectedLogCount = $null
    browserExit = $null
    browserStage = $null
    browserHttp = $null
    cleanupExit = $null
    exitCode = 2
}
$lock = $null
$startedProject = $false
$script:buildFailed = $false
$exitCode = 2
try {
    if ($BrowserSmoke -and ($Model -ne "Ollama" -or $SourceRoot -or $SkipBuild)) {
        throw "-BrowserSmoke requires Ollama, the current checkout, and image build checks."
    }
    if ($OllamaCpu -and $Model -ne "Ollama") { throw "-OllamaCpu requires Ollama." }
    if ($SourceRoot) {
        $root = (Resolve-Path -LiteralPath $SourceRoot).ProviderPath
        $topLevel = Invoke-Native "git" @("-C", $root, "rev-parse", "--show-toplevel") -Quiet
        if ($topLevel.Code -ne 0 -or (Resolve-Path -LiteralPath ($topLevel.Output[0])).ProviderPath -ne $root) {
            throw "-SourceRoot must be the root of a Git checkout."
        }
    }
    $commitResult = Invoke-Native "git" @("-C", $root, "rev-parse", "HEAD") -Quiet
    $statusResult = Invoke-Native "git" @("-C", $root, "status", "--porcelain") -Quiet
    if ($commitResult.Code -ne 0 -or $statusResult.Code -ne 0) { throw "Could not read the source checkout Git state." }
    $commit = $commitResult.Output[0]
    $dirty = @($statusResult.Output | Where-Object { $_ }).Count -gt 0
    if ($SourceRoot -and $dirty) { throw "-SourceRoot requires a clean checkout." }

    # ── Machine-wide lock: serialize shared image builds and GPU use ─────────
    # The OS releases an exclusively opened file when the owning process dies, so a
    # crashed run can never leave a stale lock behind.
    $diagnostics.phase = "lock"
    $lockRoot = if ($env:LOCALAPPDATA) { $env:LOCALAPPDATA } else { [System.IO.Path]::GetTempPath() }
    $lockDirectory = Join-Path $lockRoot "TaskMasterHub"
    New-Item -ItemType Directory -Force -Path $lockDirectory | Out-Null
    $lockPath = Join-Path $lockDirectory "ai-verify.lock"
    $deadline = (Get-Date).AddMinutes($LockTimeoutMinutes)
    $announced = $false
    while ($null -eq $lock) {
        try {
            $lock = [System.IO.File]::Open($lockPath, "OpenOrCreate", "ReadWrite", "Read")
        }
        catch [System.IO.IOException] {
            if (-not $announced) {
                $holder = try { [System.IO.File]::ReadAllText($lockPath) } catch { "unknown" }
                Write-Step "waiting for another verification run to finish: $holder"
                $announced = $true
            }
            if ((Get-Date) -gt $deadline) { throw "Timed out after $LockTimeoutMinutes minutes waiting for $lockPath." }
            Start-Sleep -Seconds 10
        }
    }
    $owner = [System.Text.Encoding]::UTF8.GetBytes("pid=$PID worktree=$root started=$((Get-Date).ToString('o'))")
    $lock.SetLength(0); $lock.Write($owner, 0, $owner.Length); $lock.Flush()

    # ── Environment ──────────────────────────────────────────────────────────────
    $diagnostics.phase = "configuration"
    $sample = Join-Path $root ".env.example"
    $settings = if ($EnvFile) { Read-EnvFile $EnvFile } else { @{} }
    foreach ($key in @("JwtSecret", "CALENDAR_DELEGATION_SIGNING_KEY", "MONGO_ROOT_PASSWORD", "AUTH_DB_PASSWORD",
            "PRODUCTS_DB_PASSWORD", "BOOKINGS_DB_PASSWORD", "NOTIFICATIONS_DB_PASSWORD", "PAYMENTS_DB_PASSWORD")) {
        Set-VerificationEnv $key ([Guid]::NewGuid().ToString("N"))
    }
    Set-VerificationEnv "COMPOSE_PROFILES" ""
    foreach ($key in @("AI_CHAT_HISTORY_MESSAGE_LIMIT", "AI_ON_DEMAND_SEARCH_ENABLED", "JEV_CATEGORY_MODE",
            "JEV_CATEGORY_SEMANTIC_PROVIDER", "JEV_CATEGORY_MODEL", "JEV_CATEGORY_ENDPOINT", "JEV_CATEGORY_TIMEOUT_SECONDS",
            "JEV_POLICY_VERSION", "JEV_POLICY_EVALUATED_MODEL", "JEV_POLICY_EVALUATED_CATALOG_VERSION",
            "JEV_POLICY_MINIMUM_CONFIDENCE", "JEV_POLICY_MINIMUM_PROBABILITY", "JEV_POLICY_MINIMUM_MARGIN",
            "JEV_POLICY_DISTRIBUTION_TOLERANCE", "OPENROUTER_API_KEY", "OPENROUTER_CHAT_MODEL", "OPENROUTER_HTTP_REFERER")) {
        $value = if ($settings.ContainsKey($key)) { $settings[$key] } else { [Environment]::GetEnvironmentVariable($key, "Process") }
        if ($Model -eq "Ollama" -and $key -like "OPENROUTER_*") { $value = "" }
        Set-VerificationEnv $key $value
    }
    if ($CategoryMode) { Set-VerificationEnv "JEV_CATEGORY_MODE" $CategoryMode }
    if ($Model -eq "Ollama" -and $env:JEV_CATEGORY_SEMANTIC_PROVIDER -eq "Jev" -and
        $env:JEV_CATEGORY_MODE -in @("catalog-llm", "hybrid")) {
        throw "-Model Ollama cannot run hosted Jev decisions. Set JEV_CATEGORY_SEMANTIC_PROVIDER=ChatModel or use legacy mode."
    }
    if ($Model -eq "OpenRouter" -and -not ($env:OPENROUTER_API_KEY -and $env:OPENROUTER_CHAT_MODEL)) {
        throw "-Model OpenRouter needs OPENROUTER_API_KEY and OPENROUTER_CHAT_MODEL in -EnvFile or the environment."
    }

    $compose = @("compose", "-p", $project, "--project-directory", $root, "--env-file", $sample, "-f", (Join-Path $root "docker-compose.yml"))
    if ($Model -eq "OpenRouter") { $compose += @("-f", (Join-Path $root "docker-compose.openrouter.yml")) }
    $compose += @("-f", (Join-Path $root "scripts\docker-compose.ai-verification.yml"))
    if ($OllamaCpu) { $compose += @("-f", (Join-Path $root "scripts\docker-compose.ai-verification-cpu.yml")) }
    if ($BrowserSmoke) {
        $compose += @("-f", (Join-Path $root "scripts\docker-compose.ai-verification-browser.yml"))
        $result = Invoke-Native "docker" ($compose + @("config", "--quiet")) -Quiet
        if ($result.Code -ne 0) { throw "Invalid isolated Compose configuration." }
    }

    # ── Build + start ────────────────────────────────────────────────────────────
    $diagnostics.phase = "service-builds"
    if ($SkipBuild) { Write-Step "skipping image builds" } else { Build-Images }
    if ($BrowserSmoke) {
        $diagnostics.phase = "frontend-build"
        $result = Invoke-Native "docker" @("build", "-t", "taskmaster-ai-verify-frontend", "-f",
            (Join-Path $root "frontend\Dockerfile.ai-verification"), (Join-Path $root "frontend"))
        if ($result.Code -ne 0) {
            $script:buildFailed = $true
            throw "Could not build the isolated frontend (exit $($result.Code))."
        }
    }
    $diagnostics.phase = "infrastructure"
    Write-Step "provisioning disposable project $project"
    $startedProject = $true
    $result = Invoke-Native "docker" ($compose + @("up", "-d", "--no-build", "kafka-init", "mongo", "redis", "consul"))
    if ($result.Code -ne 0) { throw "Could not start isolated infrastructure. Docker Compose must support !override (v2.24.4+)." }
    Wait-Init "kafka-init" $ReadyTimeoutSeconds
    $result = Invoke-Native "docker" @("exec", (Get-ServiceContainer "kafka"), "kafka-topics", "--list", "--bootstrap-server", "kafka:29092") -Quiet
    if ($result.Code -ne 0 -or "user-events" -cnotin $result.Output -or "payment-results" -cnotin $result.Output) {
        throw "Kafka did not provision the user and payment-result topics in $project."
    }
    if ($Model -eq "Ollama") {
        $diagnostics.phase = "ollama-init"
        $result = Invoke-Native "docker" ($compose + @("up", "-d", "--no-build", "ollama-init"))
        if ($result.Code -ne 0) { throw "Could not start isolated Ollama." }
        Wait-Init "ollama-init" ([Math]::Max($ReadyTimeoutSeconds, 900))
    }
    $diagnostics.phase = "service-startup"
    $runStart = (Get-Date).ToUniversalTime()
    Write-Step "starting isolated services: $($services.Keys -join ', ')"
    $result = Invoke-Native "docker" ($compose + @("up", "-d", "--no-build", "--no-deps") + @($services.Keys))
    if ($result.Code -ne 0) { throw "docker compose up failed." }

    $containers = foreach ($name in $services.Keys) {
        "$name=$(Get-ServiceContainer $name)"
    }

    # ── Run ──────────────────────────────────────────────────────────────────────
    $runId = (Get-Date).ToString("yyyyMMdd-HHmmss")
    $output = Join-Path $toolRoot ".verification\ai-assistant\$runId"
    $currentCommit = Invoke-Native "git" @("-C", $root, "rev-parse", "HEAD") -Quiet
    $currentStatus = Invoke-Native "git" @("-C", $root, "status", "--porcelain") -Quiet
    if ($currentCommit.Code -ne 0 -or $currentStatus.Code -ne 0 -or $commit -ne $currentCommit.Output[0]) {
        throw "Source checkout Git state changed or could not be read during setup."
    }
    $dirty = $dirty -or @($currentStatus.Output | Where-Object { $_ }).Count -gt 0
    if ($SourceRoot -and $dirty) { throw "-SourceRoot became dirty during setup." }
    $runnerArgs = @(
        "--output", $output,
        "--run-id", $runId,
        "--run-start", $runStart.ToString("o"),
        "--containers", ($containers -join ";"),
        "--isolated-project", $project,
        "--mongo-container", (Get-ServiceContainer "mongo"),
        "--scenarios", (Join-Path $root "evaluation\assistant\scenarios.v1.json"),
        "--allowlist", (Join-Path $root "evaluation\assistant\log-allowlist.json"),
        "--max-spend-usd", $MaxSpendUsd.ToString([System.Globalization.CultureInfo]::InvariantCulture),
        "--latency-scale", $(if ($Model -eq "Ollama") { "10" } else { "1" }),
        "--ready-timeout-seconds", "$ReadyTimeoutSeconds",
        "--git-commit", $commit,
        "--git-dirty", $(if ($dirty) { "true" } else { "false" }),
        "--build-checked", $(if ($SkipBuild) { "false" } else { "true" }),
        "--ollama-cpu", $(if ($OllamaCpu) { "true" } else { "false" })
    )
    if ($Repeats -gt 0) { $runnerArgs += @("--repeats", "$Repeats") }
    if ($Scenario.Count -gt 0) { $runnerArgs += @("--scenario", ($Scenario -join ",")) }

    $diagnostics.phase = "api-verifier"
    Write-Step "running scenarios (run $runId)"
    $previous = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    if ($BrowserSmoke) {
        $result = Invoke-Native "dotnet" (@("run", "--project", (Join-Path $toolRoot "scripts\AiAssistantVerificationRunner"), "--") + $runnerArgs) -Quiet
        $exitCode = $result.Code
    }
    else {
        & dotnet run --project (Join-Path $toolRoot "scripts\AiAssistantVerificationRunner") -- @runnerArgs
        $exitCode = $LASTEXITCODE
    }
    $ErrorActionPreference = $previous
    $reportPath = Join-Path $output "report.json"
    if (-not (Test-Path -LiteralPath $reportPath)) {
        Write-Host "[verify] BLOCKED: the verification runner exited with code $exitCode without writing a report"
        $exitCode = 2
    }
    else {
        Write-Step "report: $output\report.json"
        Write-Step "summary: $output\summary.md"
    }

    if ($BrowserSmoke) {
        $diagnostics.apiExit = $exitCode
        if (Test-Path -LiteralPath $reportPath) {
            $report = Get-Content -Raw -LiteralPath $reportPath | ConvertFrom-Json
            $diagnostics.tier1Passed = @($report.tier1 | Where-Object passed).Count
            $diagnostics.tier1Failed = @($report.tier1 | Where-Object { -not $_.passed }).Count
            $diagnostics.scenarios = @($report.scenarios | Select-Object id, status, passes, repeats)
            $diagnostics.unexpectedLogCount = @($report.logErrors).Count
        }
        Write-Step "API verifier exit: $exitCode"
        if ($exitCode -ne 2) {
            $diagnostics.phase = "browser-smoke"
            $diagnostics.browserExit = Invoke-BrowserSmoke
            Write-Step "browser smoke exit: $($diagnostics.browserExit)"
            if ($diagnostics.browserExit -ne 0) { $exitCode = 1 }
            if ($exitCode -eq 0) { $diagnostics.phase = "passed" }
        }
    }
}
catch {
    $reason = if ($BrowserSmoke) { "failed during $($diagnostics.phase)" } else { $_.Exception.Message }
    if ($script:buildFailed) {
        Write-Host "[verify] FAIL: $reason"
        $exitCode = 1
    }
    else {
        Write-Host "[verify] BLOCKED: $reason"
        $exitCode = 2
    }
}
finally {
    try {
        if ($startedProject) {
            $result = Invoke-Native "docker" ($compose + @("down", "--volumes", "--remove-orphans"))
            $diagnostics.cleanupExit = $result.Code
            if ($result.Code -ne 0) {
                Write-Step "BLOCKED: could not remove isolated project $project."
                $diagnostics.phase = "cleanup"
                $exitCode = 2
            }
        }
    }
    finally {
        foreach ($key in $originalEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($key, $originalEnvironment[$key], "Process")
        }
        if ($null -ne $lock) { $lock.Dispose() }
    }
}
if ($BrowserSmoke -and -not $SafeReportPath -and $output) { $SafeReportPath = Join-Path $output "safe-report.json" }
if ($BrowserSmoke -and $SafeReportPath) {
    $diagnostics.exitCode = $exitCode
    try { $diagnostics | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $SafeReportPath -Encoding UTF8 }
    catch {
        Write-Step "BLOCKED: could not save the sanitized verification report."
        $exitCode = 2
    }
}
exit $exitCode

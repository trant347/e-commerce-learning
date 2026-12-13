<#
.SYNOPSIS
Live verification of ai-assistant-service against the real Docker Compose stack.

.DESCRIPTION
Acquires a machine-wide lock, rebuilds changed service images, (re)starts the
assistant and the services it calls, creates fresh test accounts, runs the Tier 1
smoke checks and the Tier 2 scenarios in evaluation/assistant/, captures the
service logs for the run window and writes report.json + summary.md under
.verification/ai-assistant/<run id>/.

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
    [string]$Model = "OpenRouter",
    [ValidateSet("", "legacy", "catalog-llm", "hybrid")]
    [string]$CategoryMode = "",
    [string]$EnvFile = "",
    [string]$ProjectName = "e-commerce-learning",
    [double]$MaxSpendUsd = 0.5,
    [int]$Repeats = 0,
    [string[]]$Scenario = @(),
    [switch]$SkipBuild,
    [int]$LockTimeoutMinutes = 30,
    [int]$ReadyTimeoutSeconds = 300
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$services = [ordered]@{
    "ai-assistant-service"   = @{ Image = "ai-assistant-service:latest"; Dir = "ai-assistant-service"; Sources = @("ai-assistant-service"); Args = @("build", "-t", "ai-assistant-service:latest", ".") }
    "product-service"        = @{ Image = "product-service"; Dir = "product-service"; Sources = @("product-service"); Args = @("build", "--build-arg", "version=0.0.1-SNAPSHOT", "-t", "product-service", ".") }
    "calendar-service"       = @{ Image = "calendar-service"; Dir = "calendar-service"; Sources = @("calendar-service", "payment-contracts"); Args = @("build", "--build-arg", "version=0.0.1-SNAPSHOT", "-f", "Dockerfile", "-t", "calendar-service", "..") }
    "authentication-service" = @{ Image = "auth-service"; Dir = "authorization-service"; Sources = @("authorization-service"); Args = @("build", "--build-arg", "version=0.0.1-SNAPSHOT", "-t", "auth-service", ".") }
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
    if (-not $Quiet -and $code -ne 0) { $output | Select-Object -Last 40 | ForEach-Object { Write-Host "  $_" } }
    return @{ Code = $code; Output = @($output) }
}

function Resolve-EnvFile {
    $candidates = @($EnvFile, $env:TASKMASTER_ENV_FILE, (Join-Path $root ".env"))
    # Worktrees usually have no .env; fall back to the main checkout's (first `git worktree list` entry).
    $worktrees = Invoke-Native "git" @("-C", $root, "worktree", "list", "--porcelain") -Quiet
    $main = $worktrees.Output | Where-Object { $_ -like "worktree *" } | Select-Object -First 1
    if ($main) { $candidates += (Join-Path ($main.Substring(9).Trim()) ".env") }
    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) { return (Resolve-Path -LiteralPath $candidate).Path }
    }
    return $null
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
        (Invoke-Native "git" @("-C", $root, "rev-parse", "HEAD:$directory") -Quiet).Output | Select-Object -First 1
    }
    $status = Invoke-Native "git" (@("-C", $root, "status", "--porcelain", "--") + $Directories) -Quiet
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
        $arguments = @($service.Args[0], "--label", "taskmaster.source=$labelValue") + $service.Args[1..($service.Args.Count - 1)]
        Push-Location (Join-Path $root $service.Dir)
        try { $result = Invoke-Native "docker" $arguments }
        finally { Pop-Location }
        if ($result.Code -ne 0) {
            $script:buildFailed = $true
            throw "docker build for $name failed (exit $($result.Code)); fix the build and rerun."
        }
    }
}

$lock = $null
$script:buildFailed = $false
$exitCode = 2
try {
    # ── Machine-wide lock: one verification run per shared Docker stack ─────────
    # The OS releases an exclusively opened file when the owning process dies, so a
    # crashed run can never leave a stale lock behind.
    $lockDirectory = Join-Path $env:LOCALAPPDATA "TaskMasterHub"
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
    $resolvedEnv = Resolve-EnvFile
    if (-not $resolvedEnv) { throw "No .env found. Pass -EnvFile, set TASKMASTER_ENV_FILE, or create .env from .env.example." }
    Write-Step "using env file $resolvedEnv"
    $settings = Read-EnvFile $resolvedEnv
    foreach ($key in @("OPENROUTER_API_KEY", "TASKMASTER_ADMIN_USERNAME", "TASKMASTER_ADMIN_PASSWORD")) {
        if (-not [Environment]::GetEnvironmentVariable($key) -and $settings[$key]) {
            [Environment]::SetEnvironmentVariable($key, $settings[$key], "Process")
        }
    }
    if ($CategoryMode) { $env:JEV_CATEGORY_MODE = $CategoryMode }
    if ($Model -eq "OpenRouter" -and -not ($env:OPENROUTER_API_KEY -and ($env:OPENROUTER_CHAT_MODEL -or $settings["OPENROUTER_CHAT_MODEL"]))) {
        throw "-Model OpenRouter needs OPENROUTER_API_KEY and OPENROUTER_CHAT_MODEL in $resolvedEnv or the environment."
    }

    $compose = @("compose", "-p", $ProjectName, "--project-directory", $root, "--env-file", $resolvedEnv, "-f", (Join-Path $root "docker-compose.yml"))
    if ($Model -eq "OpenRouter") { $compose += @("-f", (Join-Path $root "docker-compose.openrouter.yml")) }

    # ── Build + start ────────────────────────────────────────────────────────────
    if ($SkipBuild) { Write-Step "skipping image builds" } else { Build-Images }
    $runStart = (Get-Date).ToUniversalTime()
    Write-Step "starting missing infrastructure"
    # --no-recreate starts stopped/missing containers without touching running ones.
    $result = Invoke-Native "docker" ($compose + @("up", "-d", "--no-build", "--no-recreate"))
    if ($result.Code -ne 0) { throw "docker compose up (infrastructure) failed." }
    Write-Step "recreating changed services: $($services.Keys -join ', ')"
    $result = Invoke-Native "docker" ($compose + @("up", "-d", "--no-build", "--no-deps") + @($services.Keys))
    if ($result.Code -ne 0) { throw "docker compose up failed." }

    $containers = foreach ($name in $services.Keys) {
        $id = (Invoke-Native "docker" ($compose + @("ps", "-q", $name)) -Quiet).Output | Select-Object -First 1
        if (-not $id) { throw "No running container for $name." }
        "$name=$id"
    }

    # ── Run ──────────────────────────────────────────────────────────────────────
    $runId = (Get-Date).ToString("yyyyMMdd-HHmmss")
    $output = Join-Path $root ".verification\ai-assistant\$runId"
    $commit = ((Invoke-Native "git" @("-C", $root, "rev-parse", "HEAD") -Quiet).Output | Select-Object -First 1)
    $dirty = @((Invoke-Native "git" @("-C", $root, "status", "--porcelain") -Quiet).Output | Where-Object { $_ }).Count -gt 0
    $runnerArgs = @(
        "--output", $output,
        "--run-id", $runId,
        "--run-start", $runStart.ToString("o"),
        "--containers", ($containers -join ";"),
        "--scenarios", (Join-Path $root "evaluation\assistant\scenarios.v1.json"),
        "--allowlist", (Join-Path $root "evaluation\assistant\log-allowlist.json"),
        "--max-spend-usd", $MaxSpendUsd.ToString([System.Globalization.CultureInfo]::InvariantCulture),
        "--latency-scale", $(if ($Model -eq "Ollama") { "10" } else { "1" }),
        "--ready-timeout-seconds", "$ReadyTimeoutSeconds",
        "--git-commit", $commit,
        "--git-dirty", $(if ($dirty) { "true" } else { "false" })
    )
    if ($Repeats -gt 0) { $runnerArgs += @("--repeats", "$Repeats") }
    if ($Scenario.Count -gt 0) { $runnerArgs += @("--scenario", ($Scenario -join ",")) }

    Write-Step "running scenarios (run $runId)"
    $previous = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    & dotnet run --project (Join-Path $root "scripts\AiAssistantVerificationRunner") -- @runnerArgs
    $exitCode = $LASTEXITCODE
    $ErrorActionPreference = $previous
    if (-not (Test-Path (Join-Path $output "report.json"))) {
        Write-Host "[verify] BLOCKED: the verification runner exited with code $exitCode without writing a report"
        $exitCode = 2
    }
    else {
        Write-Step "report: $output\report.json"
        Write-Step "summary: $output\summary.md"
    }
}
catch {
    if ($script:buildFailed) {
        Write-Host "[verify] FAIL: $($_.Exception.Message)"
        $exitCode = 1
    }
    else {
        Write-Host "[verify] BLOCKED: $($_.Exception.Message)"
        $exitCode = 2
    }
}
finally {
    if ($null -ne $lock) { $lock.Dispose() }
}
exit $exitCode

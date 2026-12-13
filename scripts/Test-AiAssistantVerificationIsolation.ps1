$ErrorActionPreference = "Stop"
$runner = Join-Path $PSScriptRoot "AiAssistantVerificationRunner\AiAssistantVerificationRunner.csproj"
dotnet build $runner --nologo --verbosity quiet
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$output = Join-Path ([System.IO.Path]::GetTempPath()) ("ai-verify-guard-" + [Guid]::NewGuid().ToString("N"))
$project = "taskmaster-ai-verify-00000000000000000000000000000000"
$container = "0" * 64
$services = "ai-assistant-service=$container;authentication-service=$container;product-service=$container;calendar-service=$container"

function Assert-Blocked([string]$Reason, [string[]]$Options) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $messages = dotnet run --no-build --project $runner -- --output $output @Options 2>&1
        $code = $LASTEXITCODE
    }
    finally { $ErrorActionPreference = $previous }
    if ($code -ne 2 -or ($messages -join "`n") -notlike "*$Reason*" -or (Test-Path -LiteralPath $output)) {
        throw "Expected fail-closed isolation guard: $Reason. Exit=$code. Output=$messages"
    }
}

Assert-Blocked "--isolated-project is required" @("--containers", $services)
Assert-Blocked "URL overrides are not allowed" @("--isolated-project", $project, "--product-url", "http://localhost:8080")
Assert-Blocked "Expected a disposable verification project" @("--isolated-project", "e-commerce-learning",
    "--containers", $services, "--mongo-container", $container)
Assert-Blocked "All four isolated service container IDs are required" @("--isolated-project", $project,
    "--containers", "ai-assistant-service=$container", "--mongo-container", $container)
Assert-Blocked "A full Docker container ID is required for mongo" @("--isolated-project", $project,
    "--containers", $services, "--mongo-container", "mongo")
try {
    $oldContext = $env:DOCKER_CONTEXT
    $oldHost = $env:DOCKER_HOST
    $env:DOCKER_CONTEXT = ""
    $env:DOCKER_HOST = "ssh://not-a-local-docker-endpoint"
    Assert-Blocked "Verification requires a local Docker socket or named pipe" @("--isolated-project", $project,
        "--containers", $services, "--mongo-container", $container)
}
finally {
    $env:DOCKER_CONTEXT = $oldContext
    $env:DOCKER_HOST = $oldHost
}
Assert-Blocked "Could not inspect the isolated mongo container" @("--isolated-project", $project,
    "--containers", $services, "--mongo-container", $container)
Write-Host "Verifier rejects missing, dev, overridden, and unverified targets before making requests."

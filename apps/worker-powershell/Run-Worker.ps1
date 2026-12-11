[CmdletBinding()]
param(
    [switch] $Once,
    [ValidateRange(1, 60)]
    [int] $IdleDelaySeconds = 2
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$InformationPreference = 'Continue'

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
Import-Module (Join-Path $repositoryRoot 'powershell/Core/Mcop.Worker.Core.psd1') -Force
Import-Module (Join-Path $repositoryRoot 'powershell/Providers/Mcop.Provider.Mock/Mcop.Provider.Mock.psd1') -Force

$apiUri = $env:MCOP_INTERNAL_API_URL
$workerId = $env:MCOP_WORKER_ID
if ([string]::IsNullOrWhiteSpace($apiUri) -or [string]::IsNullOrWhiteSpace($workerId)) {
    throw 'MCOP_INTERNAL_API_URL and MCOP_WORKER_ID are required.'
}

$secretText = if (-not [string]::IsNullOrWhiteSpace($env:MCOP_WORKER_SECRET_FILE)) {
    (Get-Content -Raw -LiteralPath $env:MCOP_WORKER_SECRET_FILE).Trim()
}
elseif (-not [string]::IsNullOrWhiteSpace($env:MCOP_WORKER_SECRET)) {
    $env:MCOP_WORKER_SECRET
}
else {
    throw 'MCOP_WORKER_SECRET_FILE is required outside explicit development/test execution.'
}
$secret = [Text.Encoding]::UTF8.GetBytes($secretText)
if ($secret.Length -lt 32) {
    throw 'Worker secret must contain at least 32 bytes.'
}

function Invoke-ControlPlane {
    param(
        [Parameter(Mandatory)]
        [string] $Method,
        [Parameter(Mandatory)]
        [string] $Path,
        [AllowNull()]
        [object] $Body
    )

    $request = @{
        BaseUri = $apiUri
        Method = $Method
        Path = $Path
        Body = $Body
        WorkerId = $workerId
        Secret = $secret
    }
    Invoke-McopSignedRequest @request
}

function Submit-JobCompletion {
    param(
        [Parameter(Mandatory)]
        [string] $JobId,
        [Parameter(Mandatory)]
        [hashtable] $Completion
    )

    $lastError = $null
    for ($attempt = 1; $attempt -le 3; $attempt++) {
        try {
            $result = Invoke-ControlPlane -Method POST -Path "/internal/v1/jobs/$JobId/complete" -Body $Completion
            if ($result.IsSuccess) {
                return
            }

            $lastError = "Job completion failed with status $($result.StatusCode)."
            if ($result.StatusCode -ge 400 -and $result.StatusCode -lt 500) {
                break
            }
        }
        catch {
            $lastError = $_.Exception.Message
        }

        if ($attempt -lt 3) {
            Start-Sleep -Seconds $attempt
        }
    }

    throw "Job completion could not be durably confirmed after idempotent retries: $lastError"
}

function Write-WorkerHeartbeatEvidence {
    param(
        [Parameter(Mandatory)]
        [guid] $InstanceId,
        [Parameter(Mandatory)]
        [string] $CatalogHash,
        [Parameter(Mandatory)]
        [string] $ModuleLockHash
    )

    $heartbeatFile = $env:MCOP_WORKER_HEARTBEAT_FILE
    if ([string]::IsNullOrWhiteSpace($heartbeatFile)) {
        return
    }

    $heartbeatFile = [IO.Path]::GetFullPath($heartbeatFile)
    $heartbeatDirectory = [IO.Path]::GetDirectoryName($heartbeatFile)
    if ([string]::IsNullOrWhiteSpace($heartbeatDirectory)) {
        throw 'MCOP_WORKER_HEARTBEAT_FILE must include a directory.'
    }

    [IO.Directory]::CreateDirectory($heartbeatDirectory) | Out-Null
    $temporaryFile = "$heartbeatFile.$PID.$([guid]::NewGuid().ToString('N')).tmp"
    $content = @{
        schemaVersion = 1
        workerId = $workerId
        instanceId = $InstanceId
        apiHeartbeatAt = [datetimeoffset]::UtcNow.ToString('O')
        catalogHash = $CatalogHash
        moduleLockHash = $ModuleLockHash
    } | ConvertTo-Json -Depth 4 -Compress
    try {
        [IO.File]::WriteAllText(
            $temporaryFile,
            $content,
            [Text.UTF8Encoding]::new($false))
        [IO.File]::Move($temporaryFile, $heartbeatFile, $true)
    }
    finally {
        if ([IO.File]::Exists($temporaryFile)) {
            [IO.File]::Delete($temporaryFile)
        }
    }
}

$instanceId = [guid]::NewGuid()
$operation = Get-McopMockOperationCatalog
$catalogJson = @($operation) | ConvertTo-Json -Depth 10 -Compress
$catalogHash = [Convert]::ToHexString(
    [Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($catalogJson))
).ToLowerInvariant()
$moduleLockPath = Join-Path $repositoryRoot 'powershell/modules.lock.json'
$moduleLockHash = [Convert]::ToHexString(
    [Security.Cryptography.SHA256]::HashData([IO.File]::ReadAllBytes($moduleLockPath))
).ToLowerInvariant()
$imageDigest = if ([string]::IsNullOrWhiteSpace($env:MCOP_WORKER_IMAGE_DIGEST)) {
    'local-development'
}
else {
    $env:MCOP_WORKER_IMAGE_DIGEST
}

$registration = @{
    workerId = $workerId
    instanceId = $instanceId
    imageDigest = $imageDigest
    catalogHash = $catalogHash
    moduleLockHash = $moduleLockHash
    contractVersions = @('1.0')
    operations = @($operation)
    maxConcurrency = 1
}
$registered = $null
$registrationFailure = 'API unavailable.'
for ($attempt = 1; $attempt -le 60; $attempt++) {
    $candidate = $null
    try {
        $candidate = Invoke-ControlPlane -Method POST -Path '/internal/v1/workers/register' -Body $registration
        if ($candidate.IsSuccess) {
            $registered = $candidate
            break
        }

        $registrationFailure = "status $($candidate.StatusCode)"
    }
    catch {
        $registrationFailure = $_.Exception.Message
    }

    # Een 404 betekent dat de controlplane nog aan het opstarten is en de tenant
    # nog niet kent; dat is een bekende, tijdelijke toestand waar de startuploop
    # juist voor bestaat. Elke andere 4xx is een echte afwijzing - verkeerd
    # secret, verkeerd contract - en blijft onmiddellijk fataal, zodat een
    # misconfiguratie niet achter zestig stille pogingen verdwijnt.
    if ($null -ne $candidate -and
        $candidate.StatusCode -ge 400 -and
        $candidate.StatusCode -lt 500 -and
        $candidate.StatusCode -ne 404) {
        throw "Worker registration was rejected with $registrationFailure."
    }

    if ($attempt -lt 60) {
        Start-Sleep -Seconds 1
    }
}
if ($null -eq $registered) {
    throw "Worker registration failed after bounded startup retries: $registrationFailure"
}

do {
    $heartbeat = @{
        instanceId = $instanceId
        freeSlots = 1
        status = 'healthy'
        catalogHash = $catalogHash
        moduleLockHash = $moduleLockHash
        diagnostics = @()
    }
    $heartbeatResult = Invoke-ControlPlane -Method POST -Path "/internal/v1/workers/$workerId/heartbeat" -Body $heartbeat
    if (-not $heartbeatResult.IsSuccess) {
        throw "Worker heartbeat failed with status $($heartbeatResult.StatusCode)."
    }
    Write-WorkerHeartbeatEvidence `
        -InstanceId $instanceId `
        -CatalogHash $catalogHash `
        -ModuleLockHash $moduleLockHash

    $claimBody = @{
        workerId = $workerId
        instanceId = $instanceId
        freeSlots = 1
        supportedOperations = @($operation)
    }
    $claimResult = Invoke-ControlPlane -Method POST -Path '/internal/v1/jobs/claim' -Body $claimBody
    if ($claimResult.StatusCode -eq 204) {
        if (-not $Once) {
            Start-Sleep -Seconds $IdleDelaySeconds
        }
        continue
    }
    if (-not $claimResult.IsSuccess) {
        throw "Job claim failed with status $($claimResult.StatusCode)."
    }

    $claim = $claimResult.Content | ConvertFrom-Json -AsHashtable
    $providerOperationCompleted = $false
    try {
        $jobHeartbeat = @{
            leaseId = $claim.leaseId
            executionGrant = $claim.executionGrant
            progress = @{
                phase = 'pre-execution-authorized'
                percentage = 15
                heartbeatAt = [datetimeoffset]::UtcNow.ToString('O')
            }
        }
        $jobHeartbeatResult = Invoke-ControlPlane -Method POST -Path "/internal/v1/jobs/$($claim.jobId)/heartbeat" -Body $jobHeartbeat
        if (-not $jobHeartbeatResult.IsSuccess) {
            throw "Job heartbeat or pre-execution authorization failed with status $($jobHeartbeatResult.StatusCode)."
        }

        $encodedLease = [uri]::EscapeDataString([string]$claim.leaseId)
        $encodedGrant = [uri]::EscapeDataString([string]$claim.executionGrant)
        $cancellationPath = "/internal/v1/jobs/$($claim.jobId)/cancellation?leaseId=$encodedLease&executionGrant=$encodedGrant"
        $cancellationResult = Invoke-ControlPlane -Method GET -Path $cancellationPath -Body $null
        if (-not $cancellationResult.IsSuccess) {
            throw "Job cancellation check failed with status $($cancellationResult.StatusCode)."
        }

        $cancellation = $cancellationResult.Content | ConvertFrom-Json -AsHashtable
        if ($cancellation.requested) {
            $cancelled = @{
                leaseId = $claim.leaseId
                executionGrant = $claim.executionGrant
                status = 'cancelled'
                result = @{}
                providerRequestIds = @()
                validationHints = @{ providerCallWasStarted = $false }
                redactionApplied = $true
            }
            Submit-JobCompletion -JobId ([string]$claim.jobId) -Completion $cancelled
            continue
        }

        $progress = @{
            leaseId = $claim.leaseId
            executionGrant = $claim.executionGrant
            sequence = 1
            kind = 'progress'
            timestamp = [datetimeoffset]::UtcNow.ToString('O')
            payload = @{ phase = 'typed-operation'; percentage = 50 }
        }
        $progressResult = Invoke-ControlPlane -Method POST -Path "/internal/v1/jobs/$($claim.jobId)/events" -Body $progress
        if (-not $progressResult.IsSuccess) {
            throw "Progress event failed with status $($progressResult.StatusCode)."
        }

        $operationParameters = @{
            OperationCode = [string]$claim.operationCode
            OperationVersion = [int]$claim.operationVersion
            Parameters = [hashtable]$claim.parameters
        }
        $operationResult = Invoke-McopMockOperation @operationParameters
        $providerOperationCompleted = $true
        $completion = @{
            leaseId = $claim.leaseId
            executionGrant = $claim.executionGrant
            status = 'succeeded'
            result = $operationResult
            providerRequestIds = @("mock-$($claim.jobId)")
            validationHints = @{ assertion = 'accountEnabled == false' }
            redactionApplied = $true
        }
        Submit-JobCompletion -JobId ([string]$claim.jobId) -Completion $completion
    }
    catch {
        if ($providerOperationCompleted) {
            throw
        }

        $failure = @{
            leaseId = $claim.leaseId
            executionGrant = $claim.executionGrant
            error = @{
                category = 'Validation'
                code = 'mock.workerOperationFailed'
                safeMessage = 'De typed mockworkeroperation kon niet veilig worden afgerond.'
                retryable = $false
                retryAfterSeconds = $null
                providerCode = $null
                technicalReference = 'mock-worker'
            }
            providerRequestIds = @()
            redactionApplied = $true
        }
        $null = Invoke-ControlPlane -Method POST -Path "/internal/v1/jobs/$($claim.jobId)/fail" -Body $failure
        throw
    }
}
while (-not $Once)

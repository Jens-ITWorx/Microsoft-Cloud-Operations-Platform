Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:DisableUserOperation = 'Mock.Identity.DisableUser'
$script:AllowedParameterNames = @(
    'targetId',
    'externalId',
    'reason',
    'currentAccountEnabled',
    'desiredAccountEnabled',
    'expectedProviderVersion',
    'capability',
    'protectionLevel',
    'actorId'
)

function Get-McopMockOperationCatalog {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param()

    [pscustomobject]@{
        code = $script:DisableUserOperation
        version = 1
        provider = 'mock'
    }
}

function Invoke-McopMockOperation {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)]
        [ValidateNotNullOrEmpty()]
        [string] $OperationCode,

        [Parameter(Mandatory)]
        [ValidateRange(1, 1)]
        [int] $OperationVersion,

        [Parameter(Mandatory)]
        [ValidateNotNull()]
        [hashtable] $Parameters
    )

    if ($OperationCode -cne $script:DisableUserOperation) {
        throw [System.InvalidOperationException]::new('Operation code is not allowlisted.')
    }

    $unexpected = @($Parameters.Keys | Where-Object { $_ -notin $script:AllowedParameterNames })
    if ($unexpected.Count -gt 0) {
        throw [System.ArgumentException]::new('Parameters contain unsupported fields.')
    }

    foreach ($required in @(
        'targetId',
        'externalId',
        'reason',
        'currentAccountEnabled',
        'desiredAccountEnabled',
        'expectedProviderVersion',
        'capability',
        'actorId'
    )) {
        if (-not $Parameters.ContainsKey($required)) {
            throw [System.ArgumentException]::new("Required parameter '$required' is missing.")
        }
    }

    $targetId = [System.Guid]::Empty
    if (-not [System.Guid]::TryParse([string]$Parameters.targetId, [ref]$targetId)) {
        throw [System.ArgumentException]::new('targetId must be a UUID.')
    }

    $actorId = [System.Guid]::Empty
    if (-not [System.Guid]::TryParse([string]$Parameters.actorId, [ref]$actorId)) {
        throw [System.ArgumentException]::new('actorId must be a UUID.')
    }

    $reason = [string]$Parameters.reason
    if ($reason.Trim().Length -lt 5 -or $reason.Length -gt 500) {
        throw [System.ArgumentException]::new('reason must contain 5 to 500 characters.')
    }

    if ([string]$Parameters.capability -cne 'user.disable') {
        throw [System.UnauthorizedAccessException]::new('Capability evidence does not permit this operation.')
    }

    $currentEnabled = [System.Convert]::ToBoolean($Parameters.currentAccountEnabled)
    $desiredEnabled = [System.Convert]::ToBoolean($Parameters.desiredAccountEnabled)
    if ($desiredEnabled) {
        throw [System.ArgumentException]::new('Disable-user operation only accepts desiredAccountEnabled=false.')
    }

    $providerVersion = [System.Convert]::ToInt64($Parameters.expectedProviderVersion)
    if ($providerVersion -lt 1) {
        throw [System.ArgumentOutOfRangeException]::new('expectedProviderVersion')
    }

    [pscustomobject]@{
        targetId = $targetId
        accountEnabled = $false
        status = if ($currentEnabled) { 'succeeded' } else { 'noOp' }
    }
}

Export-ModuleMember -Function @(
    'Get-McopMockOperationCatalog',
    'Invoke-McopMockOperation'
)

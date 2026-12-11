Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$requestJson = [Console]::In.ReadToEnd()
if ([string]::IsNullOrWhiteSpace($requestJson) -or $requestJson.Length -gt 2MB) {
    throw 'Exchange bridge request is empty or exceeds the safe limit.'
}
$request = $requestJson | ConvertFrom-Json -AsHashtable -Depth 30
$modulePath = Join-Path $PSScriptRoot 'Mcop.Provider.Exchange.psd1'
Import-Module $modulePath -Force -ErrorAction Stop
try {
    $invoke = @{
        OperationCode = [string]$request.operationCode
        TenantId = [string]$request.tenantId
        UserPrincipalName = [string]$request.userPrincipalName
        AccessToken = [string]$request.accessToken
        Parameters = [hashtable]$request.parameters
    }
    $result = Invoke-McopExchangeOperation @invoke
    $result | ConvertTo-Json -Depth 30 -Compress
}
finally {
    $request.accessToken = $null
    $invoke.AccessToken = $null
    $requestJson = $null
}

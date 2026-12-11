Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

<#
    .SYNOPSIS
    Herbruikbare Exchange-bridge: een proces dat meerdere alleen-lezen operations
    op één sessie uitvoert.

    De eenmalige bridge (Invoke-McopExchangeBridge.ps1) blijft het standaardpad en
    garandeert structureel dat geen Exchange-sessie langer leeft dan één operation.
    Dit script ruilt die structurele garantie in voor een garantie die per verzoek
    wordt afgedwongen: elk verzoek draagt het volledige accesstoken en
    Invoke-McopExchangeSessionOperation weigert zodra tenant, account of token
    afwijkt van de sessie waarmee is verbonden. Een sessie kan daardoor nooit
    langer leven dan het token waarmee de aanroeper zojuist is geautoriseerd.

    Protocol: één JSON-verzoek per regel op stdin, één JSON-antwoord per regel op
    stdout. Een leeg gesloten stdin beëindigt het proces.
#>

$modulePath = Join-Path $PSScriptRoot 'Mcop.Provider.Exchange.psd1'
Import-Module $modulePath -Force -ErrorAction Stop

$connected = $false

function Write-BridgeResponse {
    param([Parameter(Mandatory)] [hashtable] $Response)

    $json = $Response | ConvertTo-Json -Depth 30 -Compress
    [Console]::Out.WriteLine($json)
    [Console]::Out.Flush()
}

try {
    while ($true) {
        $line = [Console]::In.ReadLine()
        if ($null -eq $line) {
            break
        }
        if ([string]::IsNullOrWhiteSpace($line)) {
            continue
        }
        if ($line.Length -gt 2MB) {
            throw 'Exchange bridge request exceeds the safe limit.'
        }

        $request = $null
        $token = $null
        try {
            $request = $line | ConvertFrom-Json -AsHashtable -Depth 30
            $token = [string]$request.accessToken
            $tenantId = [string]$request.tenantId
            $userPrincipalName = [string]$request.userPrincipalName

            if (-not $connected) {
                Connect-McopExchangeSession `
                    -TenantId $tenantId `
                    -UserPrincipalName $userPrincipalName `
                    -AccessToken $token
                $connected = $true
            }

            $result = Invoke-McopExchangeSessionOperation `
                -OperationCode ([string]$request.operationCode) `
                -TenantId $tenantId `
                -UserPrincipalName $userPrincipalName `
                -AccessToken $token `
                -Parameters ([hashtable]$request.parameters)
            Write-BridgeResponse -Response @{ ok = $true; result = $result }
        }
        catch {
            # Fail-closed: elke afwijking sluit de sessie. Een volgend verzoek
            # bouwt een nieuwe sessie op met het dan geldende token.
            Disconnect-McopExchangeSession
            $connected = $false
            Write-BridgeResponse -Response @{
                ok = $false
                error = 'De getypeerde Exchange PowerShelloperation is veilig mislukt.'
            }
        }
        finally {
            if ($null -ne $request) {
                $request.accessToken = $null
            }
            $token = $null
            $line = $null
        }
    }
}
finally {
    if ($connected) {
        Disconnect-McopExchangeSession
    }
}

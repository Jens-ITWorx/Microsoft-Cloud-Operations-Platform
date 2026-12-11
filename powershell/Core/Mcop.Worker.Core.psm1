Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function ConvertTo-McopBase64Url {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)]
        [byte[]] $Bytes
    )

    [Convert]::ToBase64String($Bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_')
}

function New-McopSignedHeaders {
    [CmdletBinding()]
    [OutputType([hashtable])]
    param(
        [Parameter(Mandatory)]
        [ValidateSet('GET', 'POST', 'PUT', 'PATCH', 'DELETE')]
        [string] $Method,

        [Parameter(Mandatory)]
        [ValidatePattern('^/internal/v1/')]
        [string] $Path,

        [Parameter(Mandatory)]
        [ValidateNotNull()]
        [AllowEmptyString()]
        [string] $Body,

        [Parameter(Mandatory)]
        [ValidateLength(1, 128)]
        [string] $WorkerId,

        [Parameter(Mandatory)]
        [ValidateNotNull()]
        [byte[]] $Secret,

        [datetimeoffset] $Timestamp = [datetimeoffset]::UtcNow,

        [string] $Nonce = (ConvertTo-McopBase64Url -Bytes ([Security.Cryptography.RandomNumberGenerator]::GetBytes(18)))
    )

    if ($Secret.Length -lt 32) {
        throw [System.ArgumentException]::new('Worker secret must contain at least 32 bytes.')
    }

    $bodyBytes = [Text.Encoding]::UTF8.GetBytes($Body)
    $digestBytes = [Security.Cryptography.SHA256]::HashData($bodyBytes)
    $digest = 'SHA-256=' + [Convert]::ToBase64String($digestBytes)
    $timestampText = $Timestamp.ToString('O')
    $canonical = ($Method.ToUpperInvariant(), $Path, $timestampText, $Nonce, $digest) -join [char]10
    $hmac = [Security.Cryptography.HMACSHA256]::new($Secret)
    try {
        $signature = [Convert]::ToBase64String(
            $hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes($canonical))
        )
    }
    finally {
        $hmac.Dispose()
    }

    @{
        'X-MCOP-Worker-Id' = $WorkerId
        'X-MCOP-Timestamp' = $timestampText
        'X-MCOP-Nonce' = $Nonce
        'Digest' = $digest
        'X-MCOP-Signature' = $signature
    }
}

function Invoke-McopSignedRequest {
    [CmdletBinding()]
    [OutputType([pscustomobject])]
    param(
        [Parameter(Mandatory)]
        [ValidatePattern('^https?://')]
        [string] $BaseUri,

        [Parameter(Mandatory)]
        [ValidateSet('GET', 'POST', 'PUT', 'PATCH', 'DELETE')]
        [string] $Method,

        [Parameter(Mandatory)]
        [ValidatePattern('^/internal/v1/')]
        [string] $Path,

        [Parameter()]
        [AllowNull()]
        [object] $Body,

        [Parameter(Mandatory)]
        [string] $WorkerId,

        [Parameter(Mandatory)]
        [byte[]] $Secret
    )

    $bodyJson = if ($null -eq $Body) { '' } else { $Body | ConvertTo-Json -Depth 20 -Compress }
    $headerParameters = @{
        Method = $Method
        Path = $Path
        Body = $bodyJson
        WorkerId = $WorkerId
        Secret = $Secret
    }
    $headers = New-McopSignedHeaders @headerParameters

    $handler = [Net.Http.HttpClientHandler]::new()
    $client = [Net.Http.HttpClient]::new($handler)
    try {
        $request = [Net.Http.HttpRequestMessage]::new(
            [Net.Http.HttpMethod]::new($Method),
            "$($BaseUri.TrimEnd('/'))$Path"
        )
        foreach ($header in $headers.GetEnumerator()) {
            $null = $request.Headers.TryAddWithoutValidation($header.Key, [string]$header.Value)
        }

        if ($Method -ne 'GET') {
            $request.Content = [Net.Http.StringContent]::new(
                $bodyJson,
                [Text.Encoding]::UTF8,
                'application/json'
            )
        }

        $response = $client.Send($request)
        $content = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        [pscustomobject]@{
            StatusCode = [int]$response.StatusCode
            IsSuccess = $response.IsSuccessStatusCode
            Content = $content
        }
    }
    finally {
        $client.Dispose()
        $handler.Dispose()
    }
}

Export-ModuleMember -Function @(
    'New-McopSignedHeaders',
    'Invoke-McopSignedRequest'
)

BeforeAll {
    $root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
    Import-Module (Join-Path $root 'powershell/Core/Mcop.Worker.Core.psd1') -Force
}

Describe 'MCOP worker request signing' {
    It 'creates deterministic headers for fixed inputs' {
        $parameters = @{
            Method = 'POST'
            Path = '/internal/v1/jobs/claim'
            Body = '{"workerId":"worker-01"}'
            WorkerId = 'worker-01'
            Secret = [Text.Encoding]::UTF8.GetBytes('test-only-worker-key-32-bytes-minimum')
            Timestamp = [datetimeoffset]'2026-07-16T10:00:00Z'
            Nonce = 'fixed-test-nonce-0001'
        }
        $headers = New-McopSignedHeaders @parameters
        $headers.Digest | Should -Match '^SHA-256='
        $headers.'X-MCOP-Signature' | Should -Not -BeNullOrEmpty
        $headers.'X-MCOP-Timestamp' | Should -BeExactly '2026-07-16T10:00:00.0000000+00:00'
    }

    It 'rejects secrets shorter than 32 bytes' {
        {
            $parameters = @{
                Method = 'POST'
                Path = '/internal/v1/jobs/claim'
                Body = '{}'
                WorkerId = 'worker-01'
                Secret = [byte[]](1, 2, 3)
            }
            New-McopSignedHeaders @parameters
        } | Should -Throw '*at least 32 bytes*'
    }

    It 'signs an empty request body for bodyless internal operations' {
        $parameters = @{
            Method = 'GET'
            Path = '/internal/v1/jobs/example/cancellation'
            Body = ''
            WorkerId = 'worker-01'
            Secret = [Text.Encoding]::UTF8.GetBytes('test-only-worker-key-32-bytes-minimum')
            Timestamp = [datetimeoffset]'2026-07-16T10:00:00Z'
            Nonce = 'fixed-test-nonce-0002'
        }

        $headers = New-McopSignedHeaders @parameters

        $emptyDigest = [Convert]::ToBase64String(
            [Security.Cryptography.SHA256]::HashData([byte[]]::new(0))
        )
        $headers.Digest | Should -BeExactly "SHA-256=$emptyDigest"
        $headers.'X-MCOP-Signature' | Should -Not -BeNullOrEmpty
    }

    It 'binds query parameters to the worker signature' {
        $common = @{
            Method = 'GET'
            Body = ''
            WorkerId = 'worker-01'
            Secret = [Text.Encoding]::UTF8.GetBytes('test-only-worker-key-32-bytes-minimum')
            Timestamp = [datetimeoffset]'2026-07-16T10:00:00Z'
            Nonce = 'fixed-test-nonce-0003'
        }

        $expected = New-McopSignedHeaders @common -Path '/internal/v1/jobs/example/cancellation?leaseId=lease-a&executionGrant=grant-a'
        $tampered = New-McopSignedHeaders @common -Path '/internal/v1/jobs/example/cancellation?leaseId=lease-b&executionGrant=grant-a'

        $expected.'X-MCOP-Signature' | Should -Not -BeExactly $tampered.'X-MCOP-Signature'
    }
}

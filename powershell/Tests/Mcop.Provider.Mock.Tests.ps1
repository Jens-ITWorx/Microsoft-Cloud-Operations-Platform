BeforeAll {
    $root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
    Import-Module (Join-Path $root 'powershell/Providers/Mcop.Provider.Mock/Mcop.Provider.Mock.psd1') -Force

    function New-ValidParameters {
        @{
            targetId = [guid]::NewGuid().ToString()
            externalId = 'mock-user-001'
            reason = 'Bevestigde servicedeskcontrole'
            currentAccountEnabled = $true
            desiredAccountEnabled = $false
            expectedProviderVersion = 1
            capability = 'user.disable'
            protectionLevel = $null
            actorId = [guid]::NewGuid().ToString()
        }
    }
}
Describe 'Mcop.Provider.Mock operation registry' {
    It 'advertises exactly the typed disable-user operation' {
        $catalog = @(Get-McopMockOperationCatalog)
        $catalog.Count | Should -Be 1
        $catalog[0].code | Should -BeExactly 'Mock.Identity.DisableUser'
        $catalog[0].version | Should -Be 1
        $catalog[0].provider | Should -BeExactly 'mock'
    }

    It 'returns the schema-valid disabled result' {
        $invoke = @{
            OperationCode = 'Mock.Identity.DisableUser'
            OperationVersion = 1
            Parameters = New-ValidParameters
        }
        $result = Invoke-McopMockOperation @invoke
        @($result.psobject.Properties.Name | Sort-Object) | Should -Be @(
            'accountEnabled',
            'status',
            'targetId'
        )
        $result.accountEnabled | Should -BeFalse
        $result.status | Should -BeExactly 'succeeded'
    }

    It 'is idempotent when the account is already disabled' {
        $parameters = New-ValidParameters
        $parameters.currentAccountEnabled = $false
        $invoke = @{
            OperationCode = 'Mock.Identity.DisableUser'
            OperationVersion = 1
            Parameters = $parameters
        }
        $result = Invoke-McopMockOperation @invoke
        $result.status | Should -BeExactly 'noOp'
    }

    It 'rejects arbitrary operation text without evaluating it' {
        {
            $invoke = @{
                OperationCode = 'Mock.Identity.DisableUser; Get-ChildItem'
                OperationVersion = 1
                Parameters = New-ValidParameters
            }
            Invoke-McopMockOperation @invoke
        } | Should -Throw '*not allowlisted*'
    }

    It 'treats injection-like reason text only as data' {
        $parameters = New-ValidParameters
        $parameters.reason = '"; throw ''injected''; #'
        {
            $invoke = @{
                OperationCode = 'Mock.Identity.DisableUser'
                OperationVersion = 1
                Parameters = $parameters
            }
            Invoke-McopMockOperation @invoke
        } | Should -Not -Throw
    }

    It 'rejects unexpected parameter fields' {
        $parameters = New-ValidParameters
        $parameters.script = 'Get-Process'
        {
            $invoke = @{
                OperationCode = 'Mock.Identity.DisableUser'
                OperationVersion = 1
                Parameters = $parameters
            }
            Invoke-McopMockOperation @invoke
        } | Should -Throw '*unsupported fields*'
    }
}

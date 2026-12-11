BeforeAll {
    $root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
    Import-Module (Join-Path $root 'powershell/Providers/Mcop.Provider.Exchange/Mcop.Provider.Exchange.psd1') -Force
}

Describe 'Mcop.Provider.Exchange typed operation registry' {
    It 'advertises exactly five versioned Exchange operations' {
        $catalog = @(Get-McopExchangeOperationCatalog)
        $catalog.Count | Should -Be 5
        @($catalog.code | Sort-Object) | Should -Be @(
            'ExchangeOnline.Collaboration.Inventory.V1',
            'ExchangeOnline.Diagnostics.V1',
            'ExchangeOnline.Mailbox.Action.V1',
            'ExchangeOnline.Mailbox.Inventory.V1',
            'ExchangeOnline.Mailbox.Refresh.V1'
        )
        @($catalog.version | Select-Object -Unique) | Should -Be @(1)
        @($catalog.provider | Select-Object -Unique) | Should -Be @('exchange')
    }

    It 'rejects arbitrary operation text before module or token use' {
        {
            Invoke-McopExchangeOperation `
                -OperationCode 'ExchangeOnline.Mailbox.Action.V1; Get-ChildItem' `
                -TenantId 'tenant.example' `
                -UserPrincipalName 'operator@example.test' `
                -AccessToken ('x' * 64) `
                -Parameters @{}
        } | Should -Throw '*not allowlisted*'
    }

    It 'rejects unexpected browser-supplied fields before module import' {
        {
            Invoke-McopExchangeOperation `
                -OperationCode 'ExchangeOnline.Mailbox.Action.V1' `
                -TenantId 'tenant.example' `
                -UserPrincipalName 'operator@example.test' `
                -AccessToken ('x' * 64) `
                -Parameters @{
                    actionCode = 'ACT-MBX-007'
                    targetExternalId = 'mailbox-id'
                    targetObjectType = 'exchange.mailbox'
                    expectedProviderVersion = 1
                    idempotencyKey = 'fixture-key'
                    reason = 'Typed provider test'
                    script = 'Get-Process'
                }
        } | Should -Throw '*unsupported fields*'
    }

    It 'does not expose an arbitrary script or command parameter' {
        $command = Get-Command Invoke-McopExchangeOperation
        $command.Parameters.Keys | Should -Not -Contain 'Script'
        $command.Parameters.Keys | Should -Not -Contain 'Command'
        $command.Parameters.Keys | Should -Not -Contain 'FilePath'
    }

    It 'pins the repository and Gallery modules including the verified package hash' {
        $lock = Get-Content -Raw (Join-Path $root 'powershell/modules.lock.json') | ConvertFrom-Json
        $repositoryModule = $lock.modules | Where-Object name -eq 'Mcop.Provider.Exchange'
        $repositoryModule.version | Should -Be '2.0.0-rc.10'
        $repositoryModule.source | Should -Be 'repository'
        $galleryModule = $lock.modules | Where-Object name -eq 'ExchangeOnlineManagement'
        $galleryModule.version | Should -Be '3.11.1'
        $galleryModule.source | Should -Be 'PowerShellGallery'
        $galleryModule.sha256 | Should -Be '0B412656B758D8EA57978AF3EA6CD28DB8443318C86CF52375545D4341E97591'
    }
}

Describe 'Mcop.Provider.Exchange herbruikbare sessie' {
    AfterEach {
        InModuleScope Mcop.Provider.Exchange {
            $script:SessionFingerprint = $null
            $script:SessionUserPrincipalName = $null
        }
    }

    It 'weigert een muterende operation op een hergebruikte sessie' {
        {
            Invoke-McopExchangeSessionOperation `
                -OperationCode 'ExchangeOnline.Mailbox.Action.V1' `
                -TenantId 'tenant.example' `
                -UserPrincipalName 'operator@example.test' `
                -AccessToken ('a' * 64) `
                -Parameters @{ actionCode = 'ACT-MBX-007' }
        } | Should -Throw '*nooit een hergebruikte sessie*'
    }

    It 'weigert een operation wanneer er geen sessie actief is' {
        {
            Invoke-McopExchangeSessionOperation `
                -OperationCode 'ExchangeOnline.Diagnostics.V1' `
                -TenantId 'tenant.example' `
                -UserPrincipalName 'operator@example.test' `
                -AccessToken ('a' * 64) `
                -Parameters @{}
        } | Should -Throw '*no active Exchange session*'
    }

    It 'weigert een sessie die met een ander token is geopend' {
        InModuleScope Mcop.Provider.Exchange {
            $script:SessionFingerprint = Get-McopExchangeSessionFingerprint `
                -TenantId 'tenant.example' `
                -UserPrincipalName 'operator@example.test' `
                -AccessToken ('a' * 64)
        }

        {
            Invoke-McopExchangeSessionOperation `
                -OperationCode 'ExchangeOnline.Diagnostics.V1' `
                -TenantId 'tenant.example' `
                -UserPrincipalName 'operator@example.test' `
                -AccessToken ('b' * 64) `
                -Parameters @{}
        } | Should -Throw '*hoort niet bij deze tenant, dit account en dit token*'

        InModuleScope Mcop.Provider.Exchange {
            $script:SessionFingerprint | Should -BeNullOrEmpty
        }
    }

    It 'bindt de vingerafdruk aan tenant, account en token samen' {
        InModuleScope Mcop.Provider.Exchange {
            $base = Get-McopExchangeSessionFingerprint -TenantId 't1' -UserPrincipalName 'a@example.test' -AccessToken ('a' * 64)
            $same = Get-McopExchangeSessionFingerprint -TenantId 't1' -UserPrincipalName 'a@example.test' -AccessToken ('a' * 64)
            $otherToken = Get-McopExchangeSessionFingerprint -TenantId 't1' -UserPrincipalName 'a@example.test' -AccessToken ('b' * 64)
            $otherTenant = Get-McopExchangeSessionFingerprint -TenantId 't2' -UserPrincipalName 'a@example.test' -AccessToken ('a' * 64)
            $otherAccount = Get-McopExchangeSessionFingerprint -TenantId 't1' -UserPrincipalName 'b@example.test' -AccessToken ('a' * 64)
            $same | Should -Be $base
            $otherToken | Should -Not -Be $base
            $otherTenant | Should -Not -Be $base
            $otherAccount | Should -Not -Be $base
        }
    }

    It 'weigert een sessie met een te kort token' {
        {
            Connect-McopExchangeSession `
                -TenantId 'tenant.example' `
                -UserPrincipalName 'operator@example.test' `
                -AccessToken 'kort'
        } | Should -Throw '*Provider session input is invalid*'
    }
}

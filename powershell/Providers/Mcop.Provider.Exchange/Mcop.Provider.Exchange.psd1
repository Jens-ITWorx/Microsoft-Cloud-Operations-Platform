@{
    RootModule = 'Mcop.Provider.Exchange.psm1'
    ModuleVersion = '2.0.0'
    GUID = 'd62ed95e-8026-4bc9-a4ce-f4eefb8e4095'
    Author = 'MCOP'
    CompanyName = 'MCOP'
    Copyright = '(c) MCOP'
    Description = 'Typed and allowlisted Exchange Online mailbox and collaboration-read provider for MCOP.'
    PowerShellVersion = '7.6'
    FunctionsToExport = @(
        'Get-McopExchangeOperationCatalog',
        'Invoke-McopExchangeOperation',
        'Connect-McopExchangeSession',
        'Disconnect-McopExchangeSession',
        'Invoke-McopExchangeSessionOperation'
    )
    CmdletsToExport = @()
    VariablesToExport = @()
    AliasesToExport = @()
    PrivateData = @{
        PSData = @{
            Prerelease = 'rc.3'
            Tags = @('MCOP', 'ExchangeOnline', 'TypedProvider')
        }
    }
}

@{
    RootModule = 'Mcop.Provider.Mock.psm1'
    ModuleVersion = '1.0.0'
    GUID = '34f5bc8e-116c-4dc6-9fb8-2a00f0384cbe'
    Author = 'MCOP'
    CompanyName = 'MCOP'
    Copyright = 'Internal implementation'
    PowerShellVersion = '7.6'
    FunctionsToExport = @(
        'Get-McopMockOperationCatalog',
        'Invoke-McopMockOperation'
    )
    CmdletsToExport = @()
    VariablesToExport = @()
    AliasesToExport = @()
}

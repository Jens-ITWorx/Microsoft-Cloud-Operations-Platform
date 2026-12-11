@{
    RootModule = 'Mcop.Worker.Core.psm1'
    ModuleVersion = '1.0.0'
    GUID = 'f0ea8c2d-625c-4a20-8d73-c208f9f5c166'
    Author = 'MCOP'
    CompanyName = 'MCOP'
    PowerShellVersion = '7.6'
    FunctionsToExport = @(
        'New-McopSignedHeaders',
        'Invoke-McopSignedRequest'
    )
    CmdletsToExport = @()
    VariablesToExport = @()
    AliasesToExport = @()
}

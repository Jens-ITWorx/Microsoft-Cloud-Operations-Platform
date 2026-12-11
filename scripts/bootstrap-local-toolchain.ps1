[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$toolsRoot = Join-Path $repositoryRoot '.tools'
$downloadsRoot = Join-Path $toolsRoot 'downloads'
$powerShellRoot = Join-Path $toolsRoot 'powershell'
$nodeRoot = Join-Path $toolsRoot 'node-v24.14.0-win-x64'
$pesterRoot = Join-Path $toolsRoot 'modules/Pester/5.7.1'

$powerShellUri = 'https://github.com/PowerShell/PowerShell/releases/download/v7.6.10/PowerShell-7.6.10-win-x64.zip'
$powerShellHash = '7D871531806EB1646264E4BBABD9F0C30C23355591BC756BB9909448C29AE166'
$nodeUri = 'https://nodejs.org/dist/v24.14.0/node-v24.14.0-win-x64.zip'
$nodeHash = '313FA40C0D7B18575821DE8CB17483031FE07D95DE5994F6F435F3B345F85C66'
$pesterUri = 'https://www.powershellgallery.com/api/v2/package/Pester/5.7.1'
$pesterHash = '4A27904C6814A5FBE4758F8E49861F6A1994AEE77B71165A5C43C0371BA6C580'

function Get-VerifiedArchive {
    param(
        [Parameter(Mandatory)] [string] $Uri,
        [Parameter(Mandatory)] [string] $Destination,
        [Parameter(Mandatory)] [string] $ExpectedSha256
    )

    if (Test-Path -LiteralPath $Destination) {
        $existingHash = (Get-FileHash -LiteralPath $Destination -Algorithm SHA256).Hash
        if ($existingHash -eq $ExpectedSha256) {
            return
        }

        throw "Bestaand toolarchief heeft een onverwachte SHA-256: $Destination"
    }

    $partial = "$Destination.partial"
    if (Test-Path -LiteralPath $partial) {
        Remove-Item -LiteralPath $partial -Force
    }

    Invoke-WebRequest -UseBasicParsing -Uri $Uri -OutFile $partial
    $actualHash = (Get-FileHash -LiteralPath $partial -Algorithm SHA256).Hash
    if ($actualHash -ne $ExpectedSha256) {
        Remove-Item -LiteralPath $partial -Force
        throw "SHA-256-validatie faalde voor $Uri. Verwacht $ExpectedSha256, ontvangen $actualHash."
    }

    Move-Item -LiteralPath $partial -Destination $Destination
}

function Assert-ExactVersion {
    param(
        [Parameter(Mandatory)] [string] $Name,
        [Parameter(Mandatory)] [string] $Actual,
        [Parameter(Mandatory)] [string] $Expected
    )

    if ($Actual.Trim() -ne $Expected) {
        throw "$Name heeft versie '$Actual'; exact '$Expected' is vereist."
    }
}

if ([Environment]::OSVersion.Platform -ne [PlatformID]::Win32NT) {
    throw 'Deze bootstrap initialiseert de Windows .tools-runtime. Gebruik op Linux/macOS de gepinde systeempakketten en scripts/verify.sh.'
}

[Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
New-Item -ItemType Directory -Path $downloadsRoot -Force | Out-Null

$powerShellExecutable = Join-Path $powerShellRoot 'pwsh.exe'
if (-not (Test-Path -LiteralPath $powerShellExecutable)) {
    $powerShellArchive = Join-Path $downloadsRoot 'PowerShell-7.6.10-win-x64.zip'
    Get-VerifiedArchive -Uri $powerShellUri -Destination $powerShellArchive -ExpectedSha256 $powerShellHash
    New-Item -ItemType Directory -Path $powerShellRoot -Force | Out-Null
    Expand-Archive -LiteralPath $powerShellArchive -DestinationPath $powerShellRoot
}
Assert-ExactVersion `
    -Name 'PowerShell' `
    -Actual (& $powerShellExecutable -NoLogo -NoProfile -Command '$PSVersionTable.PSVersion.ToString()') `
    -Expected '7.6.10'

$nodeExecutable = Join-Path $nodeRoot 'node.exe'
if (-not (Test-Path -LiteralPath $nodeExecutable)) {
    $nodeArchive = Join-Path $downloadsRoot 'node-v24.14.0-win-x64.zip'
    Get-VerifiedArchive -Uri $nodeUri -Destination $nodeArchive -ExpectedSha256 $nodeHash
    Expand-Archive -LiteralPath $nodeArchive -DestinationPath $toolsRoot
}
Assert-ExactVersion -Name 'Node.js' -Actual (& $nodeExecutable --version) -Expected 'v24.14.0'

$pesterManifest = Join-Path $pesterRoot 'Pester.psd1'
if (-not (Test-Path -LiteralPath $pesterManifest)) {
    $pesterArchive = Join-Path $downloadsRoot 'Pester.5.7.1.zip'
    Get-VerifiedArchive -Uri $pesterUri -Destination $pesterArchive -ExpectedSha256 $pesterHash
    New-Item -ItemType Directory -Path $pesterRoot -Force | Out-Null
    Expand-Archive -LiteralPath $pesterArchive -DestinationPath $pesterRoot
}
$pesterVersion = (Test-ModuleManifest -Path $pesterManifest).Version.ToString()
Assert-ExactVersion -Name 'Pester' -Actual $pesterVersion -Expected '5.7.1'

$corepack = Join-Path $nodeRoot 'corepack.cmd'
if (-not (Test-Path -LiteralPath $corepack)) {
    throw "De gepinde Node.js-distributie bevat geen Corepack: $corepack"
}
& $corepack enable --install-directory $nodeRoot
if ($LASTEXITCODE -ne 0) {
    throw "Corepack enable faalde met exitcode $LASTEXITCODE."
}
& $corepack prepare 'pnpm@10.34.0' --activate
if ($LASTEXITCODE -ne 0) {
    throw "Corepack kon pnpm 10.34.0 niet activeren; exitcode $LASTEXITCODE."
}
$pnpm = Join-Path $nodeRoot 'pnpm.cmd'
Assert-ExactVersion -Name 'pnpm' -Actual (& $pnpm --version) -Expected '10.34.0'

Write-Host 'Lokale MCOP-toolchain is hash-gevalideerd en gereed:' -ForegroundColor Green
Write-Host "  PowerShell 7.6.10: $powerShellExecutable"
Write-Host "  Node.js 24.14.0: $nodeExecutable"
Write-Host "  pnpm 10.34.0: $pnpm"
Write-Host "  Pester 5.7.1: $pesterManifest"

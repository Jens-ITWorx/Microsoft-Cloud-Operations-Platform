[CmdletBinding()]
param(
    [string] $TestPattern,
    [switch] $FirstRun
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$stackName = if ($FirstRun) { 'first-run' } else { 'browser-stack' }
$artifactRoot = Join-Path $repositoryRoot "artifacts/$stackName"
$databasePath = Join-Path $repositoryRoot "data/mcop-$stackName.db"
$exportPath = Join-Path $repositoryRoot "data/$stackName-exports"
$dataProtectionKeyPath = Join-Path $repositoryRoot "secrets/$stackName-data-protection-key"
$apiDll = Join-Path $repositoryRoot 'apps/api/bin/Release/net10.0/Mcop.Api.dll'
$webRoot = Join-Path $repositoryRoot 'apps/web/.next/standalone'
$webServer = Join-Path $webRoot 'apps/web/server.js'
$webStaticSource = Join-Path $repositoryRoot 'apps/web/.next/static'
$webStaticTarget = Join-Path $webRoot 'apps/web/.next/static'
$webPublicSource = Join-Path $repositoryRoot 'apps/web/public'
$webPublicTarget = Join-Path $webRoot 'apps/web/public'
$workerScript = Join-Path $repositoryRoot 'apps/worker-powershell/Run-Worker.ps1'

function Resolve-McopPort {
    param(
        [Parameter(Mandatory)] [string] $EnvironmentVariable,
        [Parameter(Mandatory)] [int] $Default
    )

    $configured = [Environment]::GetEnvironmentVariable($EnvironmentVariable)
    if ([string]::IsNullOrWhiteSpace($configured)) {
        if ($Default -eq 0) {
            $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
            try {
                $listener.Start()
                return ([Net.IPEndPoint] $listener.LocalEndpoint).Port
            }
            finally {
                $listener.Stop()
            }
        }
        return $Default
    }

    $port = 0
    if (-not [int]::TryParse(
        $configured,
        [Globalization.NumberStyles]::None,
        [Globalization.CultureInfo]::InvariantCulture,
        [ref] $port) -or $port -lt 1024 -or $port -gt 65535) {
        throw "$EnvironmentVariable moet een TCP-poort tussen 1024 en 65535 bevatten."
    }
    return $port
}

$apiPort = Resolve-McopPort -EnvironmentVariable 'MCOP_BROWSER_API_PORT' -Default 8080
$webPort = Resolve-McopPort -EnvironmentVariable 'MCOP_BROWSER_WEB_PORT' -Default 0
if ($apiPort -eq $webPort) {
    throw 'De native browserstack vereist afzonderlijke API- en webpoorten.'
}
$apiOrigin = "http://127.0.0.1:$apiPort"
$webOrigin = "http://127.0.0.1:$webPort"

foreach ($required in @($apiDll, $webServer, $webStaticSource, $webPublicSource, $workerScript)) {
    if (-not (Test-Path -LiteralPath $required)) {
        throw "Vereist buildartifact ontbreekt: $required"
    }
}

New-Item -ItemType Directory -Force -Path $webStaticTarget | Out-Null
Copy-Item -Path (Join-Path $webStaticSource '*') -Destination $webStaticTarget -Recurse -Force
New-Item -ItemType Directory -Force -Path $webPublicTarget | Out-Null
Copy-Item -Path (Join-Path $webPublicSource '*') -Destination $webPublicTarget -Recurse -Force

New-Item -ItemType Directory -Force -Path $artifactRoot | Out-Null
New-Item -ItemType Directory -Force -Path (Split-Path $databasePath) | Out-Null
$resolvedRoot = [IO.Path]::GetFullPath($repositoryRoot)
$resolvedDatabase = [IO.Path]::GetFullPath($databasePath)
$resolvedExportPath = [IO.Path]::GetFullPath($exportPath)
if (-not $resolvedDatabase.StartsWith($resolvedRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Het browsertestdatabasepad valt buiten de repository.'
}
if (-not $resolvedExportPath.StartsWith($resolvedRoot, [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Het browsertestexportpad valt buiten de repository.'
}
if (Test-Path -LiteralPath $resolvedDatabase) {
    Remove-Item -LiteralPath $resolvedDatabase -Force
}
if (Test-Path -LiteralPath $resolvedExportPath) {
    Remove-Item -LiteralPath $resolvedExportPath -Recurse -Force
}

$pwshPath = if ($IsWindows -and (Test-Path -LiteralPath (Join-Path $repositoryRoot '.tools/powershell/pwsh.exe'))) {
    Join-Path $repositoryRoot '.tools/powershell/pwsh.exe'
}
else {
    (Get-Command pwsh -ErrorAction Stop).Source
}
$dotnetPath = (Get-Command dotnet -ErrorAction Stop).Source
$nodePath = (Get-Command node -ErrorAction Stop).Source
$pnpmPath = (Get-Command pnpm -ErrorAction Stop).Source

function Start-McopProcess {
    param(
        [Parameter(Mandatory)] [string] $FilePath,
        [Parameter(Mandatory)] [string[]] $ArgumentList,
        [Parameter(Mandatory)] [string] $WorkingDirectory,
        [Parameter(Mandatory)] [string] $Name
    )

    $start = @{
        FilePath = $FilePath
        ArgumentList = $ArgumentList
        WorkingDirectory = $WorkingDirectory
        RedirectStandardOutput = (Join-Path $artifactRoot "$Name.stdout.log")
        RedirectStandardError = (Join-Path $artifactRoot "$Name.stderr.log")
        PassThru = $true
    }
    if ($IsWindows) {
        $start['WindowStyle'] = 'Hidden'
    }
    Start-Process @start
}

function Wait-McopUri {
    param(
        [Parameter(Mandatory)] [string] $Uri,
        [Diagnostics.Process] $Process,
        [int] $Seconds = 60,
        # Kenmerk dat uitsluitend MCOP zelf teruggeeft. Een 2xx bewijst alleen dat
        # iets luistert; deelt een andere dienst de poort, dan haalt die de
        # wachtlus anders stilzwijgend door en denkt de gate dat de stack staat.
        [string] $ExpectedContent
    )
    $deadline = [DateTimeOffset]::UtcNow.AddSeconds($Seconds)
    $sawForeignResponder = $false
    do {
        if ($Process -and $Process.HasExited) {
            throw "Het proces voor $Uri stopte voortijdig met exitcode $($Process.ExitCode)."
        }
        try {
            $response = Invoke-WebRequest -Uri $Uri -UseBasicParsing -TimeoutSec 3
            if ($response.StatusCode -ge 200 -and $response.StatusCode -lt 300) {
                if ([string]::IsNullOrEmpty($ExpectedContent)) {
                    return
                }
                if ([string]$response.Content -like "*$ExpectedContent*") {
                    return
                }
                $sawForeignResponder = $true
            }
        }
        catch {
            Start-Sleep -Milliseconds 500
        }
    }
    while ([DateTimeOffset]::UtcNow -lt $deadline)
    if ($sawForeignResponder) {
        throw (
            "Op $Uri antwoordt een andere dienst dan MCOP: het kenmerk " +
            "'$ExpectedContent' ontbreekt. Controleer of iets anders die poort " +
            'bezet houdt en stel MCOP_BROWSER_API_PORT of MCOP_BROWSER_WEB_PORT in.')
    }
    throw "Timeout tijdens wachten op $Uri"
}

function Get-McopPropertyValue {
    param(
        [AllowNull()] [object] $InputObject,
        [Parameter(Mandatory)] [string] $Name
    )

    if ($null -eq $InputObject) {
        return $null
    }
    $property = @($InputObject.PSObject.Properties | Where-Object {
        $_.Name -ieq $Name
    } | Select-Object -First 1)
    if ($property.Count -eq 0) {
        return $null
    }
    return $property[0].Value
}

function ConvertTo-McopItems {
    param([AllowNull()] [object] $Value)

    if ($null -eq $Value) {
        return
    }
    if ($Value -is [Array]) {
        foreach ($item in $Value) {
            $item
        }
        return
    }
    $Value
}

$secret = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
$dataProtectionKey = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
New-Item -ItemType Directory -Force -Path (Split-Path $dataProtectionKeyPath) | Out-Null
[IO.File]::WriteAllText($dataProtectionKeyPath, $dataProtectionKey)
$env:ASPNETCORE_ENVIRONMENT = 'Development'
$env:MCOP_PROFILE = 'mock'
$env:MCOP_ALLOW_MOCK_AUTH = 'true'
$env:MCOP_AUTO_BOOTSTRAP_MOCK = if ($FirstRun) { 'false' } else { 'true' }
$env:MCOP_FIRST_RUN_TEST = if ($FirstRun) { 'true' } else { 'false' }
$env:MCOP_ENABLE_DEMO = if ($FirstRun) { 'false' } else { 'true' }
$env:MCOP_DEMO_SCALE = if ($FirstRun) { '1' } else { '4' }
$env:MCOP_DATABASE_PROVIDER = 'sqlite'
$env:MCOP_SQLITE_PATH = $resolvedDatabase
$env:MCOP_EXPORT_PATH = $resolvedExportPath
$env:MCOP_WORKER_SECRET = $secret
$env:MCOP_DATA_PROTECTION_KEY_FILE = $dataProtectionKeyPath
$browserPublicOrigin = [Environment]::GetEnvironmentVariable('MCOP_BROWSER_PUBLIC_ORIGIN')
$env:MCOP_PUBLIC_ORIGIN = if ([string]::IsNullOrWhiteSpace($browserPublicOrigin)) {
    $webOrigin
}
else {
    $parsedBrowserPublicOrigin = $null
    if (-not [Uri]::TryCreate(
        $browserPublicOrigin,
        [UriKind]::Absolute,
        [ref] $parsedBrowserPublicOrigin) -or
        $parsedBrowserPublicOrigin.Scheme -notin @('http', 'https') -or
        $parsedBrowserPublicOrigin.AbsolutePath -ne '/' -or
        -not [string]::IsNullOrEmpty($parsedBrowserPublicOrigin.Query) -or
        -not [string]::IsNullOrEmpty($parsedBrowserPublicOrigin.Fragment) -or
        -not [string]::IsNullOrEmpty($parsedBrowserPublicOrigin.UserInfo)) {
        throw 'MCOP_BROWSER_PUBLIC_ORIGIN moet één exacte absolute HTTP(S)-origin zijn.'
    }
    $parsedBrowserPublicOrigin.GetLeftPart([UriPartial]::Authority)
}
$env:MCOP_INTERNAL_API_URL = $apiOrigin
$env:MCOP_WORKER_ID = 'browser-worker-01'
$env:MCOP_WORKER_IMAGE_DIGEST = 'native-browser-test'
$env:MCOP_WEB_URL = $webOrigin
$env:HOSTNAME = '127.0.0.1'
$env:PORT = $webPort.ToString([Globalization.CultureInfo]::InvariantCulture)
$env:NODE_ENV = 'production'
$env:NEXT_TELEMETRY_DISABLED = '1'

$processes = [Collections.Generic.List[Diagnostics.Process]]::new()
try {
    $apiProcess = Start-McopProcess -FilePath $dotnetPath -ArgumentList @(
        $apiDll,
        '--urls',
        $apiOrigin) -WorkingDirectory $repositoryRoot -Name 'api'
    $processes.Add($apiProcess)
    # Readiness requires a fresh external worker heartbeat. Establish process
    # liveness first, then start the worker, and only then await full readiness.
    Wait-McopUri -Uri "$apiOrigin/health/live" -Process $apiProcess -Seconds 180 -ExpectedContent '"status":"healthy"'
    $workerProcess = Start-McopProcess -FilePath $pwshPath -ArgumentList @(
        '-NoLogo',
        '-NoProfile',
        '-File',
        $workerScript,
        '-IdleDelaySeconds',
        '1') -WorkingDirectory $repositoryRoot -Name 'worker'
    $processes.Add($workerProcess)
    if (-not $FirstRun) {
        Wait-McopUri -Uri "$apiOrigin/health/ready" -Process $apiProcess -ExpectedContent '"hostedLoops"'
    }
    $webProcess = Start-McopProcess -FilePath $nodePath -ArgumentList @(
        $webServer) -WorkingDirectory $webRoot -Name 'web'
    $processes.Add($webProcess)
    Wait-McopUri -Uri $webOrigin -Process $webProcess -Seconds 90 -ExpectedContent 'MCOP'

    if (-not $FirstRun) {
        $workerDeadline = [DateTimeOffset]::UtcNow.AddSeconds(30)
        $workers = @()
        $healthyWorkers = @()
        do {
            if ($workerProcess.HasExited) {
                throw (
                    "De getypeerde PowerShellworker stopte vóór registratie met exitcode {0}; " +
                    "zie artifacts/{1}/worker.stderr.log." -f
                        $workerProcess.ExitCode,
                        $stackName)
            }
            $workersResponse = Invoke-RestMethod -Uri "$apiOrigin/api/v1/workers" -TimeoutSec 3
            $workers = @(ConvertTo-McopItems -Value $workersResponse)
            $healthyWorkers = @($workers | Where-Object {
                (Get-McopPropertyValue -InputObject $_ -Name 'status') -eq 'healthy'
            })
            if ($healthyWorkers.Count -gt 0) {
                break
            }
            Start-Sleep -Milliseconds 500
        }
        while ([DateTimeOffset]::UtcNow -lt $workerDeadline)
        if ($healthyWorkers.Count -eq 0) {
            throw 'De getypeerde PowerShellworker registreerde niet als healthy.'
        }
    }

    if ([string]::IsNullOrWhiteSpace($TestPattern)) {
        & $pnpmPath test:e2e
    }
    else {
        & $pnpmPath test:e2e $TestPattern
    }
    if ($LASTEXITCODE -ne 0) {
        throw "Playwright faalde met exitcode $LASTEXITCODE."
    }

    if (-not $FirstRun) {
        if ($workerProcess.HasExited) {
            throw "De getypeerde PowerShellworker stopte tijdens de Playwright-suite met exitcode $($workerProcess.ExitCode)."
        }
        $workersAfterSuiteResponse = Invoke-RestMethod -Uri "$apiOrigin/api/v1/workers" -TimeoutSec 3
        $workersAfterSuite = @(ConvertTo-McopItems -Value $workersAfterSuiteResponse)
        $activeWorker = @($workersAfterSuite | Where-Object {
            (Get-McopPropertyValue -InputObject $_ -Name 'workerId') -eq 'browser-worker-01' -and
            (Get-McopPropertyValue -InputObject $_ -Name 'status') -eq 'healthy'
        })
        if ($activeWorker.Count -ne 1) {
            throw 'De getypeerde PowerShellworker was na de Playwright-suite niet meer healthy.'
        }
    }
}
finally {
    foreach ($process in $processes) {
        if (-not $process.HasExited) {
            Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue
            $null = $process.WaitForExit(10000)
        }
        $process.Dispose()
    }
    $env:MCOP_WORKER_SECRET = $null
    $env:MCOP_AUTO_BOOTSTRAP_MOCK = $null
    $env:MCOP_FIRST_RUN_TEST = $null
    $env:MCOP_ENABLE_DEMO = $null
    $env:MCOP_DEMO_SCALE = $null
    $env:MCOP_DATA_PROTECTION_KEY_FILE = $null
    $env:MCOP_EXPORT_PATH = $null
    $env:MCOP_PUBLIC_ORIGIN = $null
    if (Test-Path -LiteralPath $dataProtectionKeyPath) {
        Remove-Item -LiteralPath $dataProtectionKeyPath -Force
    }
    if (Test-Path -LiteralPath $resolvedExportPath) {
        Remove-Item -LiteralPath $resolvedExportPath -Recurse -Force
    }
}

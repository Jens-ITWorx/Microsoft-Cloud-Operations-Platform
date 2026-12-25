# Build only. Remove once the pinned Gallery module ships the fixed dependency set.
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$directory = '/usr/local/share/powershell/Modules/ExchangeOnlineManagement/3.11.1/netCore'
$manifest = Join-Path $directory 'Microsoft.Exchange.Management.ExoPowershellGalleryModule.deps.json'
$graph = Get-Content -LiteralPath $manifest -Raw | ConvertFrom-Json -AsHashtable
$target = $graph.targets[$graph.runtimeTarget.name]
$version = '10.0.16'
$packages = @{
    'Microsoft.Bcl.Cryptography' = '10.0.13'
    'System.Formats.Asn1' = '10.0.13'
    'System.IO.Pipelines' = '10.0.12'
    'System.Text.Encodings.Web' = '10.0.12'
    'System.Text.Json' = '10.0.12'
}

foreach ($name in $packages.Keys) {
    $oldKey = "$name/$($packages[$name])"
    $newKey = "$name/$version"
    $asset = "lib/net8.0/$name.dll"
    $destination = Join-Path $directory "$name.dll"
    $packageId = $name.ToLowerInvariant()
    $archive = Join-Path $PSScriptRoot "$packageId.$version.nupkg"
    $entry = $target[$oldKey]
    if (!$entry.runtime.Contains($asset) -or !(Test-Path -LiteralPath $destination)) {
        throw "Unexpected Exchange module layout for $oldKey"
    }

    $zip = [IO.Compression.ZipFile]::OpenRead($archive)
    try {
        [IO.Compression.ZipFileExtensions]::ExtractToFile($zip.GetEntry($asset), $destination, $true)
    } finally {
        $zip.Dispose()
    }

    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($destination)
    $assembly = [Reflection.AssemblyName]::GetAssemblyName($destination)
    if ($assembly.Name -ne $name -or $info.ProductVersion.Split('+')[0] -ne $version) {
        throw "Unexpected assembly for $newKey"
    }

    # Keep the loader graph in sync with the installed assemblies and NuGet archives.
    $entry.runtime[$asset].assemblyVersion = $assembly.Version.ToString()
    $entry.runtime[$asset].fileVersion = $info.FileVersion
    if ($entry.Contains('runtimeTargets')) {
        # The Gallery ships only the portable DLL, no browser runtime assets.
        $entry.Remove('runtimeTargets')
    }
    $target[$newKey] = $entry
    $target.Remove($oldKey)
    $library = $graph.libraries[$oldKey]
    $library.path = "$packageId/$version"
    $library.hashPath = "$packageId.$version.nupkg.sha512"
    $digest = [Security.Cryptography.SHA512]::HashData([IO.File]::ReadAllBytes($archive))
    $library.sha512 = 'sha512-' + [Convert]::ToBase64String($digest)
    $graph.libraries[$newKey] = $library
    $graph.libraries.Remove($oldKey)
    foreach ($item in $target.Values) {
        if ($item.Contains('dependencies') -and $item.dependencies.Contains($name)) {
            $item.dependencies[$name] = $version
        }
    }
}

$graph | ConvertTo-Json -Depth 100 | Set-Content -LiteralPath $manifest -Encoding utf8NoBOM

[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $OutputPath,
    [string] $ComposeProject = 'mcop'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$resolvedOutput = [IO.Path]::GetFullPath($OutputPath)
$outputDirectory = Split-Path $resolvedOutput
New-Item -ItemType Directory -Force -Path $outputDirectory | Out-Null
$containerPath = "/tmp/mcop-backup-$([guid]::NewGuid().ToString('N')).dump"

try {
    docker compose --project-name $ComposeProject exec -T postgres pg_dump --username=mcop --dbname=mcop --format=custom --file=$containerPath
    if ($LASTEXITCODE -ne 0) { throw 'pg_dump faalde.' }
    docker compose --project-name $ComposeProject cp "postgres:$containerPath" $resolvedOutput
    if ($LASTEXITCODE -ne 0) { throw 'Kopiëren van de backup faalde.' }
}
finally {
    docker compose --project-name $ComposeProject exec -T postgres rm -f $containerPath 2>$null
}

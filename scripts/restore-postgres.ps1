[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $InputPath,
    [Parameter(Mandatory)] [switch] $ConfirmRestore,
    [string] $ComposeProject = 'mcop'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if (-not $ConfirmRestore) { throw 'Gebruik -ConfirmRestore voor deze destructieve herstelbewerking.' }
$resolvedInput = (Resolve-Path -LiteralPath $InputPath).Path
$containerPath = "/tmp/mcop-restore-$([guid]::NewGuid().ToString('N')).dump"

try {
    docker compose --project-name $ComposeProject cp $resolvedInput "postgres:$containerPath"
    if ($LASTEXITCODE -ne 0) { throw 'Kopiëren van de backup faalde.' }
    docker compose --project-name $ComposeProject exec -T postgres pg_restore --username=mcop --dbname=mcop --clean --if-exists --no-owner --exit-on-error $containerPath
    if ($LASTEXITCODE -ne 0) { throw 'pg_restore faalde.' }
}
finally {
    docker compose --project-name $ComposeProject exec -T postgres rm -f $containerPath 2>$null
}

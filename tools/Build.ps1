$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
& (Join-Path $PSScriptRoot 'Prepare-Anode.ps1')
& (Join-Path $PSScriptRoot 'Build-Viewer.ps1')
dotnet build (Join-Path $root 'src\AgentDesk.Settings\AgentDesk.Settings.csproj') -c Release -o (Join-Path $root 'artifacts\DeskTandem') --nologo
if ($LASTEXITCODE -ne 0) { throw 'AgentDesk.Settings build failed.' }

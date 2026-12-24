$ErrorActionPreference = "Stop"
$dir = Split-Path -Parent $MyInvocation.MyCommand.Path
dotnet build "$dir\MacDrawer.csproj" -c Release -r win-x64
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "MacDrawer Release build succeeded."

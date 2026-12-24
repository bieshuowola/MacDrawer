param(
    [string]$Version = "",
    [string]$OutputDir = ""
)
$ErrorActionPreference = "Stop"
$projectDir = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$csproj = Get-Content (Join-Path $projectDir "MacDrawer.csproj")
    $Version = ($csproj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
    if ([string]::IsNullOrWhiteSpace($Version)) {
        throw "Could not determine Version from MacDrawer.csproj."
    }
}
if ([string]::IsNullOrWhiteSpace($OutputDir)) {
    $OutputDir = Join-Path $projectDir "release\product-$Version"
}
$publishDir = Join-Path $OutputDir "payload"

Write-Host "[1/4] Publishing MacDrawer v$Version (win-x64, framework-dependent)..."
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
New-Item -ItemType Directory -Force -Path $publishDir | Out-Null

dotnet build "$projectDir\MacDrawer.csproj" -c Release -r win-x64 --no-incremental `
    -p:Version=$Version -p:InformationalVersion=$Version `
    -p:DebugType=none -p:DebugSymbols=false
if ($LASTEXITCODE -ne 0) { throw "dotnet build failed." }

dotnet publish "$projectDir\MacDrawer.csproj" -c Release -r win-x64 --self-contained false --no-build `
    -p:Version=$Version -p:InformationalVersion=$Version `
    -p:DebugType=none -p:DebugSymbols=false -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed." }

Write-Host "[2/4] Creating portable ZIP..."
$zipPath = Join-Path $OutputDir "MacDrawer-$Version-win-x64-Portable.zip"
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path "$publishDir\*" -DestinationPath $zipPath -CompressionLevel Optimal

Write-Host "[3/4] Compiling Inno Setup installer..."
$iscc = @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
    "C:\Program Files\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1

if (-not $iscc) { throw "ISCC.exe not found." }
& $iscc "/DBuildVersion=$Version" "/DPayload=$publishDir" "/DOutputFolder=$OutputDir" "$projectDir\packaging\MacDrawer.iss"
if ($LASTEXITCODE -ne 0) { throw "ISCC compilation failed." }

Write-Host "[4/4] Generating SHA256SUMS.txt..."
$setupPath = Join-Path $OutputDir "MacDrawer-$Version-win-x64-Setup.exe"
$exePath = Join-Path $publishDir "MacDrawer.exe"
$sums = @()
foreach ($file in @($setupPath, $zipPath, $exePath)) {
    if (Test-Path $file) {
        $h = (Get-FileHash $file -Algorithm SHA256).Hash.ToLowerInvariant()
        $sums += "$h  $(Split-Path $file -Leaf)"
    }
}
Set-Content -Path (Join-Path $OutputDir "SHA256SUMS.txt") -Value $sums -Encoding ASCII
Write-Host "BUILD_PRODUCT_OK: $OutputDir"

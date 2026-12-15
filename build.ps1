# Release derle -> test -> (Inno Setup varsa) dist\ altina setup.exe uret.
# Hicbir sey indirmez, kurmaz ve sistem ayarlarina dokunmaz.
[CmdletBinding()]
param([switch]$SkipTests)

$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$sln = Join-Path $root 'src\DbRamSaver.sln'

dotnet build $sln -c Release --nologo
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

if (-not $SkipTests) {
    dotnet test $sln -c Release --no-build --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
}

$iscc = @(
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $cmd = Get-Command ISCC.exe -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}
if (-not $iscc) {
    Write-Warning 'Inno Setup 6 (ISCC.exe) bulunamadi; installer adimi atlandi. Kurmak icin: winget install JRSoftware.InnoSetup'
    return
}

[xml]$props = Get-Content (Join-Path $root 'src\Directory.Build.props')
$version = $props.Project.PropertyGroup.Version
& $iscc "/DAppVersion=$version" (Join-Path $root 'installer\DbRamSaver.iss')
if ($LASTEXITCODE -ne 0) { throw 'Installer build failed.' }
Write-Host "OK: dist\DbRamSaver-Setup-$version.exe"

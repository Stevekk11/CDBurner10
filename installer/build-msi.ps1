param(
    [string]$Version = "10.7.2.0",
    [switch]$SkipPublish
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$deployDir = Join-Path $repoRoot "deploy"
$outDir = Join-Path $PSScriptRoot "out"
$wxsPath = Join-Path $PSScriptRoot "Package.wxs"
$iconPath = Join-Path $repoRoot "src\CDBurner10.App\Assets\app.ico"
$licensePath = Join-Path $PSScriptRoot "License.rtf"
$shortVer = ($Version -split '\.')[0..2] -join '.'
$msiPath = Join-Path $outDir "CDBurner10-$shortVer-win-x64.msi"

# Sync version across Directory.Build.props, manifests, About dialog, and localized strings
$propsPath = Join-Path $repoRoot "Directory.Build.props"
if (Test-Path $propsPath) {
    $props = Get-Content -Raw $propsPath
    $props = [regex]::Replace($props, '<(Version|AssemblyVersion|FileVersion)>[^<]+</\1>', "<`$1>$Version</`$1>")
    Set-Content -Path $propsPath -Value $props -NoNewline -Encoding UTF8
}

foreach ($relManifest in @("src\CDBurner10.App\app.manifest", "src\CDBurner10.Cli\app.manifest")) {
    $manifestPath = Join-Path $repoRoot $relManifest
    if (Test-Path $manifestPath) {
        $manifest = Get-Content -Raw $manifestPath
        $manifest = [regex]::Replace($manifest, '(<assemblyIdentity\b[^>]*\bversion=")[^"]+(")', "`${1}$Version`${2}")
        Set-Content -Path $manifestPath -Value $manifest -NoNewline -Encoding UTF8
    }
}

$aboutPath = Join-Path $repoRoot "src\CDBurner10.App\Views\Dialogs\AboutDialog.xaml"
if (Test-Path $aboutPath) {
    $about = Get-Content -Raw $aboutPath
    $about = [regex]::Replace($about, 'Version\s+[0-9]+\.[0-9]+\.[0-9]+', "Version $shortVer")
    Set-Content -Path $aboutPath -Value $about -NoNewline -Encoding UTF8
}

$stringsDir = Join-Path $repoRoot "src\CDBurner10.App\Strings"
if (Test-Path $stringsDir) {
    Get-ChildItem (Join-Path $stringsDir "*.json") | ForEach-Object {
        $json = Get-Content -Raw $_.FullName
        $json = [regex]::Replace($json, '(Version|Verze|Versión|Wersja|Verzia)\s+[0-9]+\.[0-9]+\.[0-9]+', "`$1 $shortVer")
        Set-Content -Path $_.FullName -Value $json -NoNewline -Encoding UTF8
    }
}

$dotnet = "C:\Users\Monika\.dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" }

if (-not $SkipPublish) {
    Write-Host "Publishing CDBurner10.App and CDBurner10.Cli (win-x64) to $deployDir..." -ForegroundColor Cyan
    & $dotnet publish (Join-Path $repoRoot "src\CDBurner10.App\CDBurner10.App.csproj") -c Release -p:Platform=x64 -o $deployDir
    if ($LASTEXITCODE -ne 0) { throw "App publish failed." }

    & $dotnet publish (Join-Path $repoRoot "src\CDBurner10.Cli\CDBurner10.Cli.csproj") -c Release -p:Platform=x64 -o $deployDir
    if ($LASTEXITCODE -ne 0) { throw "CLI publish failed." }
}

New-Item -ItemType Directory -Force -Path $outDir | Out-Null
if (Test-Path $msiPath) { Remove-Item $msiPath -Force }

Write-Host "Building 64-bit MSI installer with WiX..." -ForegroundColor Cyan
& wix build $wxsPath `
    -arch x64 `
    -ext WixToolset.UI.wixext `
    -d "ProductVersion=$Version" `
    -d "DeployDir=$deployDir" `
    -d "AppIconPath=$iconPath" `
    -d "LicensePath=$licensePath" `
    -o $msiPath

if ($LASTEXITCODE -ne 0) { throw "WiX build failed." }

$fi = Get-Item $msiPath
Write-Host ("Built MSI: {0} ({1:N2} MB)" -f $fi.FullName, ($fi.Length / 1MB)) -ForegroundColor Green

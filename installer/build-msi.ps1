param(
    [string]$Version = "11.3.0.0",
    [switch]$SkipPublish,
    [switch]$DeployWebsite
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
$portableZipPath = Join-Path $outDir "CDBurner10-$shortVer-win-x64-portable.zip"

# Sync version across Directory.Build.props, manifests, About dialog, SettingsPage, and localized strings (UTF-8 safe)
$utf8NoBom = [System.Text.UTF8Encoding]::new($false)

$propsPath = Join-Path $repoRoot "Directory.Build.props"
if (Test-Path $propsPath) {
    $props = [System.IO.File]::ReadAllText($propsPath, $utf8NoBom)
    $props = [regex]::Replace($props, '<(Version|AssemblyVersion|FileVersion)>[^<]+</\1>', "<`$1>$Version</`$1>")
    [System.IO.File]::WriteAllText($propsPath, $props, $utf8NoBom)
}

foreach ($relManifest in @("src\CDBurner10.App\app.manifest", "src\CDBurner10.Cli\app.manifest")) {
    $manifestPath = Join-Path $repoRoot $relManifest
    if (Test-Path $manifestPath) {
        $manifest = [System.IO.File]::ReadAllText($manifestPath, $utf8NoBom)
        $manifest = [regex]::Replace($manifest, '(<assemblyIdentity\b[^>]*\bversion=")[^"]+(")', "`${1}$Version`${2}")
        [System.IO.File]::WriteAllText($manifestPath, $manifest, $utf8NoBom)
    }
}

$aboutPath = Join-Path $repoRoot "src\CDBurner10.App\Views\Dialogs\AboutDialog.xaml"
if (Test-Path $aboutPath) {
    $about = [System.IO.File]::ReadAllText($aboutPath, $utf8NoBom)
    $about = [regex]::Replace($about, 'Version\s+[0-9]+\.[0-9]+(\.[0-9]+)?', "Version $shortVer")
    [System.IO.File]::WriteAllText($aboutPath, $about, $utf8NoBom)
}

$settingsPath = Join-Path $repoRoot "src\CDBurner10.App\Views\SettingsPage.xaml"
if (Test-Path $settingsPath) {
    $settings = [System.IO.File]::ReadAllText($settingsPath, $utf8NoBom)
    $settings = [regex]::Replace($settings, 'CDBurner10 v[0-9]+\.[0-9]+(\.[0-9]+)?', "CDBurner10 v$shortVer")
    [System.IO.File]::WriteAllText($settingsPath, $settings, $utf8NoBom)
}

$stringsDir = Join-Path $repoRoot "src\CDBurner10.App\Strings"
if (Test-Path $stringsDir) {
    Get-ChildItem (Join-Path $stringsDir "*.json") | ForEach-Object {
        $json = [System.IO.File]::ReadAllText($_.FullName, $utf8NoBom)
        $json = [regex]::Replace($json, '(Version|Verze|Versi\u00f3n|Wersja|Verzia)\s+[0-9]+\.[0-9]+(\.[0-9]+)?', "`$1 $shortVer")
        [System.IO.File]::WriteAllText($_.FullName, $json, $utf8NoBom)
    }
}

$syncWebsiteScript = Join-Path $PSScriptRoot "sync-website-version.ps1"
if (Test-Path $syncWebsiteScript) {
    if ($DeployWebsite) {
        & $syncWebsiteScript -Version $Version -Deploy
    } else {
        & $syncWebsiteScript -Version $Version -SkipDeploy
    }
}

$dotnet = "C:\Users\Monika\.dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) { $dotnet = "dotnet" }

if (-not $SkipPublish) {
    if (Test-Path $deployDir) {
        Remove-Item $deployDir -Recurse -Force
    }
    Write-Host "Publishing CDBurner10.App and CDBurner10.Cli (win-x64) to $deployDir..." -ForegroundColor Cyan
    & $dotnet publish (Join-Path $repoRoot "src\CDBurner10.App\CDBurner10.App.csproj") -c Release -p:Platform=x64 -o $deployDir
    if ($LASTEXITCODE -ne 0) { throw "App publish failed." }

    & $dotnet publish (Join-Path $repoRoot "src\CDBurner10.Cli\CDBurner10.Cli.csproj") -c Release -p:Platform=x64 -o $deployDir
    if ($LASTEXITCODE -ne 0) { throw "CLI publish failed." }
}

New-Item -ItemType Directory -Force -Path $outDir | Out-Null
if (Test-Path $msiPath) { Remove-Item $msiPath -Force }

# Generate RootAppFiles.g.wxs so every root file in deploy\ uses CompanionFile="CDBurner10Exe".
# This guarantees MajorUpgrade always reinstalls runtime/WinUI/NuGet DLLs even if their FileVersion drops or differs across SDKs.
$rootFilesWxsPath = Join-Path $outDir "RootAppFiles.g.wxs"
$xmlEscape = { param([string]$s) [System.Security.SecurityElement]::Escape($s) }
$rootXmlLines = [System.Collections.Generic.List[string]]::new()
$rootXmlLines.Add('<?xml version="1.0" encoding="utf-8"?>')
$rootXmlLines.Add('<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs">')
$rootXmlLines.Add('  <Fragment>')
$rootXmlLines.Add('    <ComponentGroup Id="RootAppFiles" Directory="INSTALLFOLDER">')
$rootFiles = Get-ChildItem $deployDir -File | Sort-Object Name
$rootXmlLines.Add('      <Component Id="MainExecutableComponent" Guid="B7F1E2A9-4C3D-48E5-9A12-1F2E3D4C5B01">')
$rootXmlLines.Add(('        <File Id="CDBurner10Exe" Source="{0}" KeyPath="yes" />' -f (& $xmlEscape (Join-Path $deployDir "CDBurner10.exe"))))
$rootIdx = 0
$rootFiles | Where-Object { $_.Name -ne "CDBurner10.exe" } | ForEach-Object {
    $rootIdx++
    $rootXmlLines.Add(('        <File Id="RootFile_{0:D4}" Source="{1}" CompanionFile="CDBurner10Exe" />' -f $rootIdx, (& $xmlEscape $_.FullName)))
}
$rootXmlLines.Add('      </Component>')
$rootXmlLines.Add('    </ComponentGroup>')
$rootXmlLines.Add('    <ComponentGroup Id="SubdirAppFiles" Directory="INSTALLFOLDER">')
$rootXmlLines.Add('      <Files Include="$(var.DeployDir)\**">')
$rootFiles | ForEach-Object {
    $rootXmlLines.Add(('        <Exclude Files="{0}" />' -f (& $xmlEscape $_.FullName)))
}
$rootXmlLines.Add('      </Files>')
$rootXmlLines.Add('    </ComponentGroup>')
$rootXmlLines.Add('  </Fragment>')
$rootXmlLines.Add('</Wix>')
[System.IO.File]::WriteAllLines($rootFilesWxsPath, $rootXmlLines, $utf8NoBom)

Write-Host "Building 64-bit MSI installer with WiX..." -ForegroundColor Cyan
& wix build $wxsPath $rootFilesWxsPath `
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

if (Test-Path $portableZipPath) { Remove-Item $portableZipPath -Force }
Write-Host "Creating portable ZIP archive..." -ForegroundColor Cyan
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $deployDir,
    $portableZipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false
)
$zipArchive = [System.IO.Compression.ZipFile]::Open($portableZipPath, [System.IO.Compression.ZipArchiveMode]::Update)
try {
    $flagEntry = $zipArchive.CreateEntry("portable.flag")
    $flagStream = $flagEntry.Open()
    $flagStream.Dispose()
}
finally {
    $zipArchive.Dispose()
}

$pfi = Get-Item $portableZipPath
Write-Host ("Built Portable ZIP: {0} ({1:N2} MB)" -f $pfi.FullName, ($pfi.Length / 1MB)) -ForegroundColor Green

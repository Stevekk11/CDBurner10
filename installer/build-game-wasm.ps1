param(
    [string]$SourceDir = "",
    [string]$OutDir = ""
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $repoRoot "docs\game"
}

if ([string]::IsNullOrWhiteSpace($SourceDir)) {
    $parentDir = Split-Path -Parent $repoRoot
    $candidates = @(
        (Join-Path $PSScriptRoot "optical-order"),
        (Join-Path $repoRoot "optical-order"),
        (Join-Path $parentDir "optical-order"),
        (Join-Path $parentDir "firing-order")
    )
    foreach ($c in $candidates) {
        if (Test-Path -LiteralPath (Join-Path $c "firing-order.cpp")) {
            $SourceDir = $c
            break
        }
    }
}

if ([string]::IsNullOrWhiteSpace($SourceDir) -or -not (Test-Path -LiteralPath (Join-Path $SourceDir "firing-order.cpp"))) {
    throw "Could not locate firing-order.cpp. Pass -SourceDir pointing to Stevekk11/optical-order."
}

$emppCmd = Get-Command "em++" -ErrorAction SilentlyContinue
if (-not $emppCmd) { $emppCmd = Get-Command "em++.bat" -ErrorAction SilentlyContinue }
if (-not $emppCmd) {
    throw "Emscripten compiler (em++) not found on PATH. Install/activate emsdk before running this script."
}

$srcFile = Join-Path $SourceDir "firing-order.cpp"
$bridgeFile = Join-Path $PSScriptRoot "optical-order-wasm-bridge.cpp"
if (-not (Test-Path -LiteralPath $bridgeFile)) {
    throw "Missing WASM bridge source: $bridgeFile"
}

$utf8NoBom = [System.Text.UTF8Encoding]::new($false)
$lines = [System.IO.File]::ReadAllLines($srcFile, $utf8NoBom)

$startIdx = -1
$endIdx = -1
for ($i = 0; $i -lt $lines.Length; $i++) {
    if ($startIdx -lt 0 -and $lines[$i].Trim() -eq '#include <algorithm>') {
        $startIdx = $i
    }
    if ($startIdx -ge 0 -and $lines[$i] -like '*//  8. WAV FILES*') {
        $endIdx = $i
        break
    }
}

if ($startIdx -lt 0 -or $endIdx -le $startIdx) {
    throw "Failed to extract portable simulation core from $srcFile (start=$startIdx, end=$endIdx)."
}

$buildTemp = Join-Path ([System.IO.Path]::GetTempPath()) ("optical-order-wasm-" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $buildTemp -Force | Out-Null

try {
    $coreLines = $lines[$startIdx..($endIdx - 1)]
    $bridgeText = [System.IO.File]::ReadAllText($bridgeFile, $utf8NoBom)
    $combinedSource = ($coreLines -join "`n") + "`n`n" + $bridgeText

    $combinedCpp = Join-Path $buildTemp "optical_order_wasm.cpp"
    $objFile = Join-Path $buildTemp "optical_order_wasm.o"
    $exportsFile = Join-Path $buildTemp "exports.txt"

    [System.IO.File]::WriteAllText($combinedCpp, $combinedSource, $utf8NoBom)

    $exportedFunctions = @(
        "_sim_init",
        "_sim_get_drive_count",
        "_sim_get_drive_name",
        "_sim_get_drive_blurb",
        "_sim_get_drive_quirk",
        "_sim_get_drive_max_rpm",
        "_sim_get_drive_has_burn_proof",
        "_sim_get_tip_count",
        "_sim_get_tip",
        "_sim_get_disaster_count",
        "_sim_get_disaster",
        "_sim_select_drive",
        "_sim_set_throttle",
        "_sim_set_brake",
        "_sim_set_seek_storm",
        "_sim_set_auto_cav",
        "_sim_set_anti_vib",
        "_sim_set_auto_demo",
        "_sim_shift_zone",
        "_sim_eject",
        "_sim_seek_blip",
        "_sim_scratch",
        "_sim_underrun",
        "_sim_set_mic",
        "_sim_set_volume",
        "_sim_render",
        "_sim_get_telemetry",
        "_malloc",
        "_free"
    )
    [System.IO.File]::WriteAllText($exportsFile, ($exportedFunctions -join ","), $utf8NoBom)

    if (-not (Test-Path -LiteralPath $OutDir)) {
        New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
    }
    $outJs = Join-Path $OutDir "optical-order.js"

    Write-Host "Compiling Optical Order C++17 core to WebAssembly object..." -ForegroundColor Cyan
    & $emppCmd.Source -c $combinedCpp -o $objFile -std=c++17 -O3 -flto "-I$SourceDir" -Wall
    if ($LASTEXITCODE -ne 0) {
        throw "em++ compile step failed with exit code $LASTEXITCODE."
    }

    Write-Host "Linking Optical Order WebAssembly ES6 module -> $outJs" -ForegroundColor Cyan
    & $emppCmd.Source $objFile -o $outJs `
        -O3 -flto `
        '-sSTRICT' `
        '-sEXPORT_ES6' `
        '-sENVIRONMENT=web,worker' `
        '-sALLOW_MEMORY_GROWTH' `
        "-sEXPORTED_FUNCTIONS=@$exportsFile" `
        '-sEXPORTED_RUNTIME_METHODS=HEAPF32,HEAPF64,HEAP32,UTF8ToString'
    if ($LASTEXITCODE -ne 0) {
        throw "em++ link step failed with exit code $LASTEXITCODE."
    }

    $outWasm = Join-Path $OutDir "optical-order.wasm"
    if (-not (Test-Path -LiteralPath $outJs) -or -not (Test-Path -LiteralPath $outWasm)) {
        throw "Expected WASM outputs were not generated in $OutDir."
    }

    $jsSize = (Get-Item -LiteralPath $outJs).Length
    $wasmSize = (Get-Item -LiteralPath $outWasm).Length
    Write-Host ("Optical Order WASM built successfully: optical-order.js ({0:N0} B), optical-order.wasm ({1:N0} B)" -f $jsSize, $wasmSize) -ForegroundColor Green
}
finally {
    if (Test-Path -LiteralPath $buildTemp) {
        Remove-Item -LiteralPath $buildTemp -Recurse -Force -ErrorAction SilentlyContinue
    }
}

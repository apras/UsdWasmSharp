# Fetch the prebuilt imaging WASM module from GitHub Releases and verify it.
# Windows counterpart of scripts/fetch-module.sh; requires PowerShell 7+
# (for System.IO.Compression.BrotliStream). See that script for the
# distribution design. Usage:
#   ./scripts/fetch-module.ps1 v0.3.1
#   (repo defaults to apras/UsdWasmSharp; override with
#    $env:USD_WASM_SHARP_REPO = "owner/repo")
param([string]$Version = "v0.3.1")
$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$Out = if ($env:OUT) { $env:OUT } else { Join-Path $RepoRoot "native/usd_imaging.wasm" }

$Repo = if ($env:USD_WASM_SHARP_REPO) { $env:USD_WASM_SHARP_REPO } else { "apras/UsdWasmSharp" }
if ($env:USD_WASM_SHARP_MODULE_URL) {
    $Url = $env:USD_WASM_SHARP_MODULE_URL
} else {
    $Url = "https://github.com/$Repo/releases/download/$Version/usd_imaging.wasm.br"
}
# Verify against the .sha256 asset published with the SAME release,
# not the committed native/usd_imaging.wasm.sha256: release assets are
# rebuilt in CI from the tagged tree and a rebuild is not guaranteed
# byte-identical to a local build, so the committed file (the
# local-build reference) would not match.
if ($env:USD_WASM_SHARP_SHA256_URL) {
    $ShaUrl = $env:USD_WASM_SHARP_SHA256_URL
} elseif ($env:USD_WASM_SHARP_MODULE_URL) {
    if ($Url.EndsWith(".br")) { $ShaUrl = $Url.Substring(0, $Url.Length - 3) + ".sha256" } else { $ShaUrl = "$Url.sha256" }
} else {
    $ShaUrl = "https://github.com/$Repo/releases/download/$Version/usd_imaging.wasm.sha256"
}

$Tmp = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName())
New-Item -ItemType Directory $Tmp | Out-Null
try {
    $Br = Join-Path $Tmp "usd_imaging.wasm.br"
    $Wasm = Join-Path $Tmp "usd_imaging.wasm"
    $ShaFile = Join-Path $Tmp "usd_imaging.wasm.sha256"
    Write-Host "downloading $Url"
    Invoke-WebRequest -Uri $Url -OutFile $Br
    Write-Host "downloading $ShaUrl"
    Invoke-WebRequest -Uri $ShaUrl -OutFile $ShaFile

    Write-Host "decompressing (brotli)"
    $in = [IO.File]::OpenRead($Br)
    $outStream = [IO.File]::Create($Wasm)
    $brotli = New-Object IO.Compression.BrotliStream($in, [IO.Compression.CompressionMode]::Decompress)
    $brotli.CopyTo($outStream)
    $brotli.Dispose(); $outStream.Dispose(); $in.Dispose()

    $Expected = (Get-Content $ShaFile).Split(" ")[0].Trim()
    $Actual = (Get-FileHash $Wasm -Algorithm SHA256).Hash.ToLower()
    if ($Actual -ne $Expected) {
        throw "sha256 mismatch: expected $Expected, actual $Actual -- refusing to install"
    }
    New-Item -ItemType Directory -Force (Split-Path -Parent $Out) | Out-Null
    Move-Item -Force $Wasm $Out
    Write-Host "installed $Out (sha256 verified: $Actual)"
} finally {
    Remove-Item -Recurse -Force $Tmp -ErrorAction SilentlyContinue
}

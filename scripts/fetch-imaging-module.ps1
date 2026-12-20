# Fetch the prebuilt imaging WASM module from GitHub Releases and verify it.
# Windows counterpart of scripts/fetch-module.sh; requires PowerShell 7+
# (for System.IO.Compression.BrotliStream). See that script for the
# distribution design. Usage:
#   ./scripts/fetch-module.ps1 v0.1.0
#   (repo defaults to apras/UsdWasmSharp; override with
#    $env:USD_WASM_SHARP_REPO = "owner/repo")
param([string]$Version = "v0.1.0")
$ErrorActionPreference = "Stop"

$RepoRoot = Split-Path -Parent $PSScriptRoot
$Out = if ($env:OUT) { $env:OUT } else { Join-Path $RepoRoot "native/usd_imaging.wasm" }
$ExpectedFile = Join-Path $RepoRoot "native/usd_imaging.wasm.sha256"

$Repo = if ($env:USD_WASM_SHARP_REPO) { $env:USD_WASM_SHARP_REPO } else { "apras/UsdWasmSharp" }
if ($env:USD_WASM_SHARP_MODULE_URL) {
    $Url = $env:USD_WASM_SHARP_MODULE_URL
} else {
    $Url = "https://github.com/$Repo/releases/download/$Version/usd_imaging.wasm.br"
}

$Tmp = Join-Path ([IO.Path]::GetTempPath()) ([IO.Path]::GetRandomFileName())
New-Item -ItemType Directory $Tmp | Out-Null
try {
    $Br = Join-Path $Tmp "usd_imaging.wasm.br"
    $Wasm = Join-Path $Tmp "usd_imaging.wasm"
    Write-Host "downloading $Url"
    Invoke-WebRequest -Uri $Url -OutFile $Br

    Write-Host "decompressing (brotli)"
    $in = [IO.File]::OpenRead($Br)
    $outStream = [IO.File]::Create($Wasm)
    $brotli = New-Object IO.Compression.BrotliStream($in, [IO.Compression.CompressionMode]::Decompress)
    $brotli.CopyTo($outStream)
    $brotli.Dispose(); $outStream.Dispose(); $in.Dispose()

    $Expected = (Get-Content $ExpectedFile).Split(" ")[0].Trim()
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

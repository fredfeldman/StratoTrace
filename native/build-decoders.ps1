<#
.SYNOPSIS
    Builds the rs1729 sonde decoders into native/bin as Windows x64 executables.

.DESCRIPTION
    The decoders are C99 and use <complex.h>, which MSVC does not support, so a GCC-family
    toolchain is required. This script auto-detects one of:

      1. MinGW-w64 gcc on PATH            (winget install BrechtSanders.WinLibs.POSIX.UCRT)
      2. MSYS2 mingw64 gcc                (C:\msys64\mingw64\bin\gcc.exe)
      3. WSL with the mingw-w64 cross-compiler
         (wsl sudo apt install gcc-mingw-w64-x86-64)

.PARAMETER Source
    Path to a clone of https://github.com/rs1729/RS. Defaults to the vendored reference clone.

.PARAMETER Decoders
    Which decoders to build. Defaults to rs41mod only, matching the current phase.
#>
[CmdletBinding()]
param(
    [string]$Source,
    [string[]]$Decoders = @('rs41mod'),
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'

# $PSScriptRoot is not reliably populated in param defaults under Windows PowerShell 5.1.
$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
if (-not $Source) { $Source = Join-Path $scriptRoot '..\SDRReferences\rs1729-RS' }
if (-not $OutputDirectory) { $OutputDirectory = Join-Path $scriptRoot 'bin' }

$modDirectory = Join-Path $Source 'demod\mod'
if (-not (Test-Path $modDirectory)) {
    throw "rs1729 sources not found at '$modDirectory'. Clone https://github.com/rs1729/RS first."
}

# Objects each decoder links against, from demod/mod/Makefile.
$sharedSources = @{
    'rs41mod'       = @('demod_mod.c', 'bch_ecc_mod.c')
    'rs92mod'       = @('demod_mod.c', 'bch_ecc_mod.c')
    'lms6Xmod'      = @('demod_mod.c', 'bch_ecc_mod.c')
    'meisei100mod'  = @('demod_mod.c', 'bch_ecc_mod.c')
    'cf06ht03mod'   = @('demod_mod.c', 'bch_ecc_mod.c')
    'dfm09mod'      = @('demod_mod.c')
    'm10mod'        = @('demod_mod.c')
    'mXXmod'        = @('demod_mod.c')
    'm10m20mod'     = @('demod_mod.c')
    'imet54mod'     = @('demod_mod.c')
    'mp3h1mod'      = @('demod_mod.c')
    'mts01mod'      = @('demod_mod.c')
}

function Find-Toolchain {
    $gcc = Get-Command gcc -ErrorAction SilentlyContinue
    if ($gcc) {
        return [pscustomobject]@{ Kind = 'native'; Path = $gcc.Source }
    }

    $msys = 'C:\msys64\mingw64\bin\gcc.exe'
    if (Test-Path $msys) {
        return [pscustomobject]@{ Kind = 'native'; Path = $msys }
    }

    if (Get-Command wsl -ErrorAction SilentlyContinue) {
        $cross = (wsl -- bash -lc 'command -v x86_64-w64-mingw32-gcc' 2>$null)
        if ($LASTEXITCODE -eq 0 -and $cross) {
            return [pscustomobject]@{ Kind = 'wsl'; Path = $cross.Trim() }
        }
    }

    return $null
}

$toolchain = Find-Toolchain
if (-not $toolchain) {
    Write-Error @'
No GCC-family toolchain found. Install one of:

  winget install BrechtSanders.WinLibs.POSIX.UCRT.LLVM      (MinGW-w64, no admin needed)
  winget install MSYS2.MSYS2                                (then: pacman -S mingw-w64-x86_64-gcc)
  wsl sudo apt install gcc-mingw-w64-x86-64                 (cross-compile from WSL)

MSVC cannot build these sources: they require C99 <complex.h>.
'@
    exit 1
}

Write-Host "Toolchain: $($toolchain.Kind) -> $($toolchain.Path)" -ForegroundColor Cyan

# cc1.exe resolves its dependencies against PATH; without this gcc fails silently with no output.
if ($toolchain.Kind -eq 'native') {
    $toolchainBin = Split-Path -Parent $toolchain.Path
    if (($env:PATH -split ';') -notcontains $toolchainBin) {
        $env:PATH = "$toolchainBin;$env:PATH"
    }
}

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null

# Build GPL sources in a scratch directory that is never part of the application build.
# The injected C lives in native/patches and is GPL-3.0; keeping it there rather than inline
# keeps this script and the application sources free of GPL-derived code.
$patchedDirectory = Join-Path $scriptRoot 'build'
if (Test-Path $patchedDirectory) { Remove-Item $patchedDirectory -Recurse -Force }
New-Item -ItemType Directory -Force -Path $patchedDirectory | Out-Null
Copy-Item (Join-Path $modDirectory '*.c') $patchedDirectory
Copy-Item (Join-Path $modDirectory '*.h') $patchedDirectory

$patchFile = Join-Path $scriptRoot 'patches\rs-stream-read.c.inc'
if (-not (Test-Path $patchFile)) {
    throw "Streaming-read patch not found at '$patchFile'."
}

$helper = Get-Content $patchFile -Raw

$demodPath = Join-Path $patchedDirectory 'demod_mod.c'
$demod = Get-Content $demodPath -Raw

if ($demod -notmatch '#include "demod_mod\.h"') {
    throw 'Could not find the demod_mod.h include anchor; upstream layout changed.'
}

# A MatchEvaluator avoids $-escaping issues in the replacement text.
$regex = [regex]'#include "demod_mod\.h"'
$demod = $regex.Replace($demod, { param($m) $helper }, 1)

# Only the streaming reads carry a bps/8 element size; the WAV header reads must stay strict.
$lines = $demod -split "`r?`n"
$patchedReads = 0
for ($i = 0; $i -lt $lines.Count; $i++) {
    if ($lines[$i] -match 'bps/8' -and $lines[$i] -match '\bfread\(') {
        $lines[$i] = $lines[$i] -replace '\bfread\(', 'fread_full('
        $patchedReads++
    }
}

if ($patchedReads -lt 4) {
    throw "Expected to patch at least 4 streaming reads, patched $patchedReads."
}

Set-Content -Path $demodPath -Value ($lines -join "`r`n") -Encoding ASCII
Write-Host "Patched $patchedReads streaming reads in demod_mod.c" -ForegroundColor Yellow

$modDirectory = $patchedDirectory

foreach ($decoder in $Decoders) {
    $entry = Join-Path $modDirectory "$decoder.c"
    if (-not (Test-Path $entry)) {
        Write-Warning "Skipping '$decoder': $entry not found."
        continue
    }

    $sources = @("$decoder.c") + $sharedSources[$decoder]
    $target = Join-Path $OutputDirectory "$decoder.exe"

    Write-Host "Building $decoder..." -NoNewline

    # -DCYGWIN enables the _setmode(stdin, _O_BINARY) call, which upstream guards behind that
    # symbol. Without it MinGW leaves stdin in Windows TEXT mode: CRLF is translated and byte
    # 0x1A is treated as end-of-file, so piped IQ is corrupted and truncated. Decoding from a
    # file argument works either way, which is what makes this so easy to miss.
    $defines = '-DCYGWIN'

    if ($toolchain.Kind -eq 'native') {
        Push-Location $modDirectory
        try {
            & $toolchain.Path -O3 $defines -o $target @sources -lm
            $failed = $LASTEXITCODE -ne 0
        }
        finally {
            Pop-Location
        }
    }
    else {
        $wslMod = (wsl -- wslpath -a ($modDirectory -replace '\\', '/'))
        $wslOut = (wsl -- wslpath -a ($target -replace '\\', '/'))
        $joined = $sources -join ' '
        wsl -- bash -lc "cd '$($wslMod.Trim())' && $($toolchain.Path) -O3 $defines -o '$($wslOut.Trim())' $joined -lm"
        $failed = $LASTEXITCODE -ne 0
    }

    if ($failed) {
        Write-Host " FAILED" -ForegroundColor Red
        exit 1
    }

    Write-Host " -> $target" -ForegroundColor Green
}

Write-Host "`nDone. Decoders in $OutputDirectory" -ForegroundColor Cyan
Get-ChildItem $OutputDirectory -Filter *.exe | Select-Object Name, Length

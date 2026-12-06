<#
.SYNOPSIS
    Builds the StratoTrace Windows installer.

.DESCRIPTION
    1. Publishes the app self-contained for win-x64, so no .NET runtime is needed on the target.
    2. Copies the rs1729 decoders from native\bin into the app's native\bin folder.
    3. Stages the licences and, because the decoders are GPL-3.0, their complete corresponding
       source: the patched sources they were compiled from (native\build), the stream-read patch
       and the build script (see THIRD-PARTY-NOTICES.txt, "If you distribute the decoder binaries").
    4. Compiles installer\StratoTrace.iss with Inno Setup 6.

    The result is artifacts\installer\StratoTrace-<version>-Setup.exe. The version comes from
    <Version> in Directory.Build.props.

    Needs: the .NET 10 SDK, Inno Setup 6, and the decoders built by native\build-decoders.ps1.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$InnoSetupCompiler
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path | Split-Path -Parent

[xml]$props = Get-Content (Join-Path $root 'Directory.Build.props')
$version = ($props.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
if (-not $version) { throw 'No <Version> in Directory.Build.props.' }
Write-Host "StratoTrace $version"

if (-not $InnoSetupCompiler) {
    $InnoSetupCompiler = @(
        "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
        "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
        "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $InnoSetupCompiler -or -not (Test-Path $InnoSetupCompiler)) {
    throw 'Inno Setup 6 not found. Install it (winget install JRSoftware.InnoSetup) or pass -InnoSetupCompiler.'
}

$decoders = Join-Path $root 'native\bin'
$decoderSource = Join-Path $root 'native\build'
if (-not (Test-Path (Join-Path $decoders 'rs41mod.exe')) -or -not (Test-Path (Join-Path $decoderSource 'rs41mod.c'))) {
    throw 'Decoders not built. Run native\build-decoders.ps1 first.'
}

$stage = Join-Path $root 'artifacts\installer-stage'
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
$app = Join-Path $stage 'app'
$licenses = Join-Path $stage 'licenses'
New-Item -ItemType Directory -Force $app, $licenses | Out-Null

# 1. The app, self-contained.
Write-Host 'Publishing the app...'
dotnet publish (Join-Path $root 'src\StratoTrace.App\StratoTrace.App.csproj') `
    -c $Configuration -r win-x64 --self-contained true `
    -p:PublishReadyToRun=true -p:DebugType=none -p:GenerateDocumentationFile=false `
    -o $app
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed ($LASTEXITCODE)." }

# 2. The decoders, where DecoderCatalog looks for them: <app>\native\bin.
$appDecoders = Join-Path $app 'native\bin'
New-Item -ItemType Directory -Force $appDecoders | Out-Null
Copy-Item (Join-Path $decoders '*.exe') $appDecoders

# 3. Licences, and the decoders' corresponding source.
Copy-Item (Join-Path $root 'LICENSE') (Join-Path $licenses 'StratoTrace-GPL-3.0.txt')
Copy-Item (Join-Path $root 'THIRD-PARTY-NOTICES.txt') $licenses
$gpl = Join-Path $root 'SDRReferences\rs1729-RS\LICENSE'
if (-not (Test-Path $gpl)) { throw "GPL-3.0 licence text not found at $gpl." }
Copy-Item $gpl (Join-Path $licenses 'rs1729-decoders-GPL-3.0.txt')

$sourceStage = Join-Path $stage 'decoder-source'
New-Item -ItemType Directory -Force (Join-Path $sourceStage 'src'), (Join-Path $sourceStage 'patches') | Out-Null
Copy-Item (Join-Path $decoderSource '*.c'), (Join-Path $decoderSource '*.h') (Join-Path $sourceStage 'src')
Copy-Item (Join-Path $root 'native\patches\*') (Join-Path $sourceStage 'patches')
Copy-Item (Join-Path $root 'native\build-decoders.ps1') $sourceStage
Copy-Item $gpl (Join-Path $sourceStage 'LICENSE')

$revision = ''
$upstream = Join-Path $root 'SDRReferences\rs1729-RS'
if (Test-Path (Join-Path $upstream '.git')) {
    $revision = (git -C $upstream rev-parse HEAD 2>$null)
}
@"
Source code of the radiosonde decoders shipped with StratoTrace $version
========================================================================

The decoder programs in StratoTrace's native\bin folder (rs41mod.exe, rs92mod.exe, dfm09mod.exe,
m10m20mod.exe, imet54mod.exe, meisei100mod.exe, lms6Xmod.exe, mp3h1mod.exe, mts01mod.exe,
dft_detect.exe) are built from rs1729/RS, https://github.com/rs1729/RS
$(if ($revision) { "at revision $revision" } else { '' })
and are licensed under the GNU General Public License version 3 (see LICENSE).

  src\                 the exact sources they were compiled from, with the stream-read patch
                       already applied
  patches\             the StratoTrace patch (GPL-3.0) that lets the decoders read a live
                       stream from stdin
  build-decoders.ps1   the script that copies the upstream sources, applies the patch and
                       compiles them with MinGW-w64 gcc (-DCYGWIN, so stdin is binary)

StratoTrace itself runs these programs as separate processes and exchanges only IQ samples and
JSON text with them; none of their code is part of the StratoTrace application.
"@ | Set-Content -Encoding utf8 (Join-Path $sourceStage 'README.txt')

Compress-Archive -Path (Join-Path $sourceStage '*') -DestinationPath (Join-Path $licenses 'rs1729-decoders-source.zip') -Force
Remove-Item $sourceStage -Recurse -Force

# 4. The installer.
Write-Host 'Compiling the installer...'
& $InnoSetupCompiler "/DAppVersion=$version" "/DStageDir=$stage" (Join-Path $PSScriptRoot 'StratoTrace.iss')
if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed ($LASTEXITCODE)." }

$setup = Join-Path $root "artifacts\installer\StratoTrace-$version-Setup.exe"
Write-Host "Installer: $setup ($([math]::Round((Get-Item $setup).Length / 1MB, 1)) MB)"

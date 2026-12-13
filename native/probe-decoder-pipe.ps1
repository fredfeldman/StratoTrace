# Feeds a decoder continuously through a pipe, to check whether the streaming-read patch is
# still needed once stdin is genuinely in binary mode (-DCYGWIN).
param(
    [Parameter(Mandatory = $true)][string]$Exe,
    # The RS41 recording at the root of the repository, unless another is given.
    [string]$Capture = (Join-Path $PSScriptRoot '..\radiosonde.2022-02-15T13_23_20_419.wav')
)

$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $Exe
$psi.Arguments = '--json --ecc --ptu --IQ 0.3278 --lpIQ'
$psi.RedirectStandardInput = $true
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
$psi.UseShellExecute = $false

$p = [System.Diagnostics.Process]::Start($psi)

# Stream the capture faster than real time so the pipe is repeatedly drained and refilled.
$fs = [IO.File]::OpenRead((Resolve-Path $Capture).Path)
$buf = New-Object byte[] 12500
$sw = [Diagnostics.Stopwatch]::StartNew()
$written = 0

try {
    while ($sw.Elapsed.TotalSeconds -lt 20 -and -not $p.HasExited) {
        $n = $fs.Read($buf, 0, $buf.Length)
        if ($n -le 0) { break }
        $p.StandardInput.BaseStream.Write($buf, 0, $n)
        $p.StandardInput.BaseStream.Flush()
        $written += $n
        Start-Sleep -Milliseconds 20
    }
}
catch {
    Write-Host "write failed after $written bytes: $($_.Exception.Message)"
}

$exited = $p.HasExited
if (-not $exited) {
    $p.StandardInput.Close()
    $null = $p.WaitForExit(5000)
}

$out = $p.StandardOutput.ReadToEnd()
$frames = ([regex]::Matches($out, '(?m)^\{')).Count

Write-Host "wrote $written bytes in $([math]::Round($sw.Elapsed.TotalSeconds,1))s; exited-early=$exited; frames=$frames"

if (-not $p.HasExited) { $p.Kill() }
$fs.Close()

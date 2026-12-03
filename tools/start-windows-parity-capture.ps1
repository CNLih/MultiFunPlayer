[CmdletBinding()]
param(
    [string] $ExecutablePath = (Join-Path $PSScriptRoot 'MultiFunPlayer.exe'),
    [string] $CaptureDirectory = (Join-Path $PSScriptRoot ('capture-' + (Get-Date -Format 'yyyyMMdd-HHmmss'))),
    [ValidatePattern('^[A-Z][0-9]$')]
    [string] $Axis = 'L0'
)

$ErrorActionPreference = 'Stop'
$exe = (Resolve-Path -LiteralPath $ExecutablePath).Path
$capture = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($CaptureDirectory)
if (Test-Path -LiteralPath $capture) { throw "Capture path already exists: $capture" }

$variables = @{
    MFP_PARITY_CAPTURE_DIR = $capture
    MFP_PARITY_CAPTURE_AXIS = $Axis
    MFP_PARITY_CASE = "desktop-$($Axis.ToLowerInvariant())"
    MFP_PARITY_ROUTE = 'internal'
}
$previous = @{}
foreach ($name in $variables.Keys) {
    $previous[$name] = [Environment]::GetEnvironmentVariable($name, 'Process')
    [Environment]::SetEnvironmentVariable($name, $variables[$name], 'Process')
}
try {
    Write-Host 'Disable physical outputs. Use Internal, load one script, and close the app normally when done.'
    $process = Start-Process -FilePath $exe -WorkingDirectory (Split-Path -Parent $exe) -PassThru -Wait
    if ($process.ExitCode -ne 0) { throw "Desktop process exited with code $($process.ExitCode)." }
}
finally {
    foreach ($name in $variables.Keys) { [Environment]::SetEnvironmentVariable($name, $previous[$name], 'Process') }
}
$manifest = Get-Content -Raw -LiteralPath (Join-Path $capture 'manifest.json') | ConvertFrom-Json
if (-not $manifest.completed -or $manifest.droppedSamples -ne 0 -or $manifest.samples -le 0) {
    throw "Capture has no usable result: $capture"
}
Write-Host "Capture ready: $capture ($($manifest.samples) samples)"

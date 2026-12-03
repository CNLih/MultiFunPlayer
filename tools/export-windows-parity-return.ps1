[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)] [string] $CaptureDirectory,
    [Parameter(Mandatory = $true)] [string] $PlayedScript,
    [Parameter(Mandatory = $true)] [string] $SanitizedSettings,
    [string] $OutputPath = (Join-Path $PWD 'windows-parity-return.zip')
)

$ErrorActionPreference = 'Stop'
$capture = (Resolve-Path -LiteralPath $CaptureDirectory).Path
$script = (Resolve-Path -LiteralPath $PlayedScript).Path
$settings = (Resolve-Path -LiteralPath $SanitizedSettings).Path
$output = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($OutputPath)
if ([IO.Path]::GetExtension($output) -ine '.zip' -or (Test-Path -LiteralPath $output)) {
    throw 'Use a new .zip output path.'
}
if ((Get-Item -LiteralPath $settings).Length -gt 65536 -or (Get-Item -LiteralPath $script).Length -gt 16777216) {
    throw 'Settings or script are too large for a parity return.'
}
$metadata = Get-Content -Raw -LiteralPath $settings | ConvertFrom-Json
$properties = @($metadata.PSObject.Properties.Name | Sort-Object)
if (($properties -join ',') -cne 'axes,singleAxis,sync' -or $metadata.singleAxis -cnotmatch '^[A-Z][0-9]$' -or
    @($metadata.axes).Count -eq 0 -or $null -eq $metadata.sync) {
    throw 'Supply the sanitized replay settings only (axes, singleAxis, sync); do not use the original desktop settings file.'
}
$manifestPath = Join-Path $capture 'manifest.json'
$manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
if ($manifest.schemaVersion -ne 1 -or $manifest.kind -cne 'desktop-wpf-live-tap' -or
    $manifest.completed -ne $true -or $manifest.samples -le 0 -or $manifest.droppedSamples -ne 0 -or
    $manifest.axis -cne $metadata.singleAxis) {
    throw 'Capture is incomplete or its axis differs from the recorded settings.'
}
function FileHashLower([string] $Path) {
    return (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash.ToLowerInvariant()
}
$id = [guid]::NewGuid().ToString('N')
$tmp = Join-Path ([IO.Path]::GetTempPath()) ('mfp-parity-return-' + $id)
$zipTmp = $output + '.partial-' + $id
try {
    $reference = Join-Path $tmp 'reference'
    [IO.Directory]::CreateDirectory($reference) | Out-Null
    $receiptFiles = [ordered]@{}
    foreach ($name in @('manifest.json', 'frames.csv', 'timeline.jsonl')) {
        $src = Join-Path $capture $name
        $dst = Join-Path $reference $name
        $limit = if ($name -eq 'manifest.json') { 65536 } else { 67108864 }
        if ((Get-Item -LiteralPath $src).Length -gt $limit) { throw "Capture file too large: $name" }
        Copy-Item -LiteralPath $src -Destination $dst
        $receiptFiles["reference/$name"] = FileHashLower $dst
    }
    if ($receiptFiles['reference/frames.csv'] -cne $manifest.framesSha256 -or
        $receiptFiles['reference/timeline.jsonl'] -cne $manifest.timelineSha256) {
        throw 'Capture file hashes differ from the capture manifest.'
    }
    $fixture = Join-Path $tmp 'fixture.funscript'
    $cleanSettings = Join-Path $tmp 'sanitized-settings.json'
    Copy-Item -LiteralPath $script -Destination $fixture
    Copy-Item -LiteralPath $settings -Destination $cleanSettings
    $receiptFiles['fixture.funscript'] = FileHashLower $fixture
    $receiptFiles['sanitized-settings.json'] = FileHashLower $cleanSettings
    $receipt = Join-Path $tmp 'receipt.json'
    @{ schemaVersion = 1; kind = 'windows-capture-return'; files = $receiptFiles } |
        ConvertTo-Json -Depth 5 | Set-Content -LiteralPath $receipt -Encoding UTF8
    Add-Type -AssemblyName System.IO.Compression
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $archive = [IO.Compression.ZipFile]::Open($zipTmp, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($entry in (@($receiptFiles.Keys) + @('receipt.json'))) {
            # Explicit forward slashes keep the ZIP member names portable.
            [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $tmp $entry), $entry) | Out-Null
        }
    }
    finally { $archive.Dispose() }
    [IO.File]::Move($zipTmp, $output)
    Write-Host "Upload only this ZIP in T3: $output"
}
finally {
    if (Test-Path -LiteralPath $zipTmp) { Remove-Item -LiteralPath $zipTmp -Force }
    if (Test-Path -LiteralPath $tmp) { Remove-Item -LiteralPath $tmp -Recurse -Force }
}

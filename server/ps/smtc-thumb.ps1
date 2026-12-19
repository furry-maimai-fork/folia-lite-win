param(
    [Parameter(Mandatory = $true)][string]$SourceAppId,
    [Parameter(Mandatory = $true)][string]$OutFile
)

# One-shot SMTC thumbnail extractor for the Folia SMTC Bridge mod.
# Windows PowerShell 5.1 only (WinRT projection).

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName System.Runtime.WindowsRuntime

$managerType = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType = WindowsRuntime]
$propertiesType = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties, Windows.Media.Control, ContentType = WindowsRuntime]
$streamType = [Windows.Storage.Streams.IRandomAccessStreamWithContentType, Windows.Storage.Streams, ContentType = WindowsRuntime]
$asTaskMethod = [System.WindowsRuntimeSystemExtensions].GetMethods() |
    Where-Object {
        $_.Name -eq 'AsTask' -and
        $_.IsGenericMethodDefinition -and
        $_.GetGenericArguments().Count -eq 1 -and
        $_.GetParameters().Count -eq 1
    } |
    Select-Object -First 1

function Wait-WinRtOperation {
    param(
        [Parameter(Mandatory = $true)]$Operation,
        [Parameter(Mandatory = $true)][Type]$ResultType
    )
    $task = $script:asTaskMethod.MakeGenericMethod($ResultType).Invoke($null, @($Operation))
    return $task.GetAwaiter().GetResult()
}

function Write-Result {
    param([hashtable]$Result)
    [Console]::Out.WriteLine(($Result | ConvertTo-Json -Compress))
    [Console]::Out.Flush()
}

try {
    $manager = Wait-WinRtOperation -Operation $managerType::RequestAsync() -ResultType $managerType
    $session = @($manager.GetSessions()) | Where-Object {
        [string]$_.SourceAppUserModelId -eq $SourceAppId
    } | Select-Object -First 1
    if (-not $session) {
        Write-Result @{ ok = $false; reason = 'no-session' }
        exit 2
    }

    $properties = Wait-WinRtOperation -Operation $session.TryGetMediaPropertiesAsync() -ResultType $propertiesType
    if ($null -eq $properties -or $null -eq $properties.Thumbnail) {
        Write-Result @{ ok = $false; reason = 'no-thumbnail' }
        exit 3
    }

    $stream = Wait-WinRtOperation -Operation $properties.Thumbnail.OpenReadAsync() -ResultType $streamType
    $asStream = [System.IO.WindowsRuntimeStreamExtensions].GetMethods() |
        Where-Object { $_.Name -eq 'AsStreamForRead' -and $_.GetParameters().Count -eq 1 } |
        Select-Object -First 1
    $dotnetStream = $asStream.Invoke($null, @($stream))

    $directory = [System.IO.Path]::GetDirectoryName($OutFile)
    if ($directory -and -not [System.IO.Directory]::Exists($directory)) {
        [System.IO.Directory]::CreateDirectory($directory) | Out-Null
    }
    $file = [System.IO.File]::Create($OutFile)
    try {
        $dotnetStream.CopyTo($file)
    } finally {
        $file.Close()
        $dotnetStream.Close()
    }

    $bytes = [System.IO.File]::ReadAllBytes($OutFile)
    $mimeType = 'image/png'
    if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xFF -and $bytes[1] -eq 0xD8 -and $bytes[2] -eq 0xFF) {
        $mimeType = 'image/jpeg'
    } elseif ($bytes.Length -ge 12 -and $bytes[0] -eq 0x52 -and $bytes[1] -eq 0x49 -and $bytes[2] -eq 0x46 -and $bytes[3] -eq 0x46) {
        $mimeType = 'image/webp'
    } elseif ($bytes.Length -ge 3 -and $bytes[0] -eq 0x47 -and $bytes[1] -eq 0x49 -and $bytes[2] -eq 0x46) {
        $mimeType = 'image/gif'
    }

    Write-Result @{ ok = $true; path = $OutFile; bytes = $bytes.Length; mimeType = $mimeType }
} catch {
    Write-Result @{ ok = $false; reason = 'error'; message = $_.Exception.Message }
    exit 1
}


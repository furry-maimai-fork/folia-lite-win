param(
    [ValidateSet('play', 'pause', 'toggle', 'next', 'previous')][string]$Action = 'toggle',
    [string]$SourceAppId = ''
)

# One-shot SMTC transport control for the Folia SMTC Bridge mod.
# Windows PowerShell 5.1 only (WinRT projection).

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName System.Runtime.WindowsRuntime

$managerType = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType = WindowsRuntime]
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
    $sessions = @($manager.GetSessions()) | Where-Object {
        $source = [string]$_.SourceAppUserModelId
        $source -ne 'top.izuna.foliamajor' -and $source -notmatch '^(?i:folia)(\.exe)?$'
    }
    if ($SourceAppId) {
        $sessions = @($sessions | Where-Object { [string]$_.SourceAppUserModelId -eq $SourceAppId })
    }
    if ($sessions.Count -eq 0) {
        Write-Result @{ ok = $false; reason = 'no-session' }
        exit 2
    }

    $playing = @($sessions | Where-Object {
        try { [string]$_.GetPlaybackInfo().PlaybackStatus -eq 'Playing' } catch { $false }
    })
    $session = if ($playing.Count -gt 0) { $playing[0] } else { $sessions[0] }

    $ok = $false
    switch ($Action) {
        'play' { $ok = Wait-WinRtOperation -Operation $session.TryPlayAsync() -ResultType ([bool]) }
        'pause' { $ok = Wait-WinRtOperation -Operation $session.TryPauseAsync() -ResultType ([bool]) }
        'toggle' { $ok = Wait-WinRtOperation -Operation $session.TryTogglePlayPauseAsync() -ResultType ([bool]) }
        'next' { $ok = Wait-WinRtOperation -Operation $session.TrySkipNextAsync() -ResultType ([bool]) }
        'previous' { $ok = Wait-WinRtOperation -Operation $session.TrySkipPreviousAsync() -ResultType ([bool]) }
    }

    Write-Result @{ ok = [bool]$ok; action = $Action; source = [string]$session.SourceAppUserModelId }
} catch {
    Write-Result @{ ok = $false; action = $Action; reason = 'error'; message = $_.Exception.Message }
    exit 1
}


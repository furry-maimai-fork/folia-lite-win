param(
    [int]$IntervalMs = 450,
    [string]$ExcludeAppId = 'top.izuna.foliamajor'
)

# Persistent Windows SMTC watcher for the Folia SMTC Bridge mod.
# Emits one compact JSON object per poll on stdout. Windows PowerShell 5.1 only
# (PowerShell 7 does not project the Windows.Media.Control WinRT types).

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
$OutputEncoding = [System.Text.UTF8Encoding]::new($false)

Add-Type -AssemblyName System.Runtime.WindowsRuntime

$managerType = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionManager, Windows.Media.Control, ContentType = WindowsRuntime]
$propertiesType = [Windows.Media.Control.GlobalSystemMediaTransportControlsSessionMediaProperties, Windows.Media.Control, ContentType = WindowsRuntime]
$asTaskMethod = [System.WindowsRuntimeSystemExtensions].GetMethods() |
    Where-Object {
        $_.Name -eq 'AsTask' -and
        $_.IsGenericMethodDefinition -and
        $_.GetGenericArguments().Count -eq 1 -and
        $_.GetParameters().Count -eq 1
    } |
    Select-Object -First 1

if (-not $asTaskMethod) {
    throw 'Windows Runtime AsTask adapter not found.'
}

function Wait-WinRtOperation {
    param(
        [Parameter(Mandatory = $true)]$Operation,
        [Parameter(Mandatory = $true)][Type]$ResultType
    )
    $task = $script:asTaskMethod.MakeGenericMethod($ResultType).Invoke($null, @($Operation))
    return $task.GetAwaiter().GetResult()
}

function Get-StatusText {
    param($Session)
    try {
        return [string]$Session.GetPlaybackInfo().PlaybackStatus
    } catch {
        return 'Unknown'
    }
}

function Get-PlaybackRate {
    param($Session)
    try {
        $rate = $Session.GetPlaybackInfo().PlaybackRate
        if ($null -eq $rate) { return 1.0 }
        $value = [double]$rate
        if ($value -lt 0.25 -or $value -gt 4.0) { return 1.0 }
        return $value
    } catch {
        return 1.0
    }
}

function Get-TimeSpanMs {
    param($Value)
    if ($null -eq $Value) { return 0 }
    try {
        return [long][Math]::Round(([TimeSpan]$Value).TotalMilliseconds)
    } catch {
        return 0
    }
}

function Get-SessionSnapshot {
    param($Session, [string]$StickySource)

    $source = [string]$Session.SourceAppUserModelId
    $status = Get-StatusText -Session $Session
    $snapshot = [ordered]@{
        source = $source
        status = $status
        title = ''
        artist = ''
        album = ''
        trackNumber = 0
        durationMs = 0
        positionMs = 0
        lastUpdatedMs = 0
        rate = 1.0
        hasThumbnail = $false
        hasTimeline = $false
    }

    try {
        $properties = Wait-WinRtOperation -Operation $Session.TryGetMediaPropertiesAsync() -ResultType $propertiesType
        if ($null -ne $properties) {
            $snapshot.title = [string]$properties.Title
            $snapshot.artist = [string]$properties.Artist
            $snapshot.album = [string]$properties.AlbumTitle
            $snapshot.trackNumber = [int]$properties.TrackNumber
            $snapshot.hasThumbnail = ($null -ne $properties.Thumbnail)
        }
    } catch {
        $snapshot.title = ''
        $snapshot.artist = ''
        $snapshot.album = ''
        $snapshot.hasThumbnail = $false
    }

    try {
        $timeline = $Session.GetTimelineProperties()
        if ($null -ne $timeline) {
            $startMs = Get-TimeSpanMs -Value $timeline.StartTime
            $endMs = Get-TimeSpanMs -Value $timeline.EndTime
            $positionMs = Get-TimeSpanMs -Value $timeline.Position
            $snapshot.positionMs = $positionMs
            $snapshot.durationMs = if ($endMs -gt $startMs) { $endMs - $startMs } else { 0 }
            $snapshot.hasTimeline = $snapshot.durationMs -gt 0
            try {
                $updated = $timeline.LastUpdatedTime
                if ($null -ne $updated -and $updated.Year -gt 2000) {
                    $snapshot.lastUpdatedMs = [long]$updated.ToUnixTimeMilliseconds()
                }
            } catch {
                $snapshot.lastUpdatedMs = 0
            }
        }
    } catch {
        $snapshot.hasTimeline = $false
    }

    $snapshot.rate = Get-PlaybackRate -Session $Session
    return $snapshot
}

function Test-ExcludedSource {
    param([string]$Source)
    if ([string]::IsNullOrWhiteSpace($Source)) { return $true }
    if ($Source -eq $script:ExcludeAppId) { return $true }
    if ($Source -match '^(?i:folia)(\.exe)?$') { return $true }
    return $false
}

function Select-Session {
    param($Sessions, [string]$StickySource)

    $eligible = @($Sessions | Where-Object {
        -not (Test-ExcludedSource -Source ([string]$_.SourceAppUserModelId))
    })
    if ($eligible.Count -eq 0) {
        return $null
    }

    $playing = @($eligible | Where-Object { (Get-StatusText -Session $_) -eq 'Playing' })
    if ($playing.Count -gt 0) {
        $sticky = $playing | Where-Object { $_.SourceAppUserModelId -eq $StickySource } | Select-Object -First 1
        if ($sticky) { return $sticky }
        return $playing | Select-Object -First 1
    }

    $paused = @($eligible | Where-Object {
        $status = Get-StatusText -Session $_
        return $status -eq 'Paused' -or $status -eq 'Changing' -or $status -eq 'Opened'
    })
    if ($paused.Count -gt 0) {
        $sticky = $paused | Where-Object { $_.SourceAppUserModelId -eq $StickySource } | Select-Object -First 1
        if ($sticky) { return $sticky }
        return $paused | Select-Object -First 1
    }

    $stickyAny = $eligible | Where-Object { $_.SourceAppUserModelId -eq $StickySource } | Select-Object -First 1
    if ($stickyAny) { return $stickyAny }
    return $eligible | Select-Object -First 1
}

$manager = $null
while ($null -eq $manager) {
    try {
        $manager = Wait-WinRtOperation -Operation $managerType::RequestAsync() -ResultType $managerType
    } catch {
        $message = $_.Exception.Message
        $line = [ordered]@{ type = 'watcher-error'; message = $message; at = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() }
        [Console]::Out.WriteLine(($line | ConvertTo-Json -Compress))
        [Console]::Out.Flush()
        Start-Sleep -Milliseconds 1500
    }
}

$stickySource = ''
while ($true) {
    $started = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds()
    try {
        $sessions = @($manager.GetSessions())
        $available = @($sessions | ForEach-Object {
            [ordered]@{ source = [string]$_.SourceAppUserModelId; status = (Get-StatusText -Session $_) }
        })
        $chosen = Select-Session -Sessions $sessions -StickySource $stickySource

        if ($null -eq $chosen) {
            $line = [ordered]@{
                type = 'snapshot'
                at = $started
                hasSession = $false
                available = $available
            }
        } else {
            $stickySource = [string]$chosen.SourceAppUserModelId
            $snapshot = Get-SessionSnapshot -Session $chosen -StickySource $stickySource
            $snapshot['type'] = 'snapshot'
            $snapshot['at'] = $started
            $snapshot['hasSession'] = $true
            $snapshot['available'] = $available
            $line = $snapshot
        }

        [Console]::Out.WriteLine(($line | ConvertTo-Json -Compress -Depth 5))
        [Console]::Out.Flush()
    } catch {
        $line = [ordered]@{
            type = 'snapshot-error'
            at = $started
            message = $_.Exception.Message
        }
        [Console]::Out.WriteLine(($line | ConvertTo-Json -Compress))
        [Console]::Out.Flush()
    }

    $elapsed = [DateTimeOffset]::UtcNow.ToUnixTimeMilliseconds() - $started
    $wait = [Math]::Max(100, $IntervalMs - $elapsed)
    Start-Sleep -Milliseconds $wait
}

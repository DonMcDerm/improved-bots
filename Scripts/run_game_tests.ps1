#Requires -Version 7.0
param(
    # Exact scenario names (e.g. "smoke.round.bot","loadout.quality.upgrade"). Comma-separated strings are split.
    [string[]]$Name = @(),
    # Scenario name prefixes (e.g. "smoke.","loadout."). Combined with -Name; neither given runs every scenario.
    [string[]]$Prefix = @(),
    # List registered scenarios (no run) and exit.
    [switch]$List,
    # Emit full JSON report instead of one-line per-test summaries.
    [switch]$Json,
    [int]$Port = 17777,
    # Seconds each long-poll request blocks (the bridge caps this at 120).
    [int]$WaitSeconds = 25,
    # Give up after this many seconds overall.
    [int]$MaxSeconds = 1800
)

# Starts an in-game scenario run via DebugBridge and long-polls (POST /test, then GET /test?wait=N)
# until it finishes. Exits 1 if any scenario failed, 2 on bridge/timeout errors.

$ErrorActionPreference = 'Stop'
$base = "http://127.0.0.1:$Port/test"
$deadline = (Get-Date).AddSeconds($MaxSeconds)
$requestTimeout = $WaitSeconds + 30

function Split-List([string[]]$values) {
    @($values | ForEach-Object { $_ -split ',' } | ForEach-Object { $_.Trim() } | Where-Object { $_ })
}

if ($List) {
    try {
        $snap = Invoke-RestMethod -Uri "${base}?wait=0" -TimeoutSec 30
    } catch {
        Write-Error "DebugBridge request failed: $($_.Exception.Message)"
        exit 2
    }
    $snap.tests | ForEach-Object { "{0,-55} {1}" -f $_.name, $_.description }
    exit 0
}

function Write-Progress-Line($progress) {
    if (-not $progress) { return }
    Write-Host ("[{0}/{1}] running {2} ({3:0}s)" -f $progress.index, $progress.total, $progress.current, $progress.elapsedSeconds)
}

try {
    $body = ''
    # @() is required: a function returning one item unrolls to a scalar, which would serialize as a JSON
    # string instead of an array (and the bridge would then treat the filter as empty and run everything).
    $names = @(Split-List $Name)
    $prefixes = @(Split-List $Prefix)
    $selection = @{}
    if ($names.Count -gt 0) { $selection.names = $names }
    if ($prefixes.Count -gt 0) { $selection.prefixes = $prefixes }
    if ($selection.Count -gt 0) { $body = $selection | ConvertTo-Json -Compress }

    $resp = Invoke-WebRequest -Method Post -Uri "${base}?wait=$WaitSeconds" -ContentType 'application/json' `
        -Body $body -TimeoutSec $requestTimeout -UseBasicParsing
    $data = $resp.Content | ConvertFrom-Json

    if ($resp.StatusCode -eq 202) {
        Write-Progress-Line $data.progress
        do {
            if ((Get-Date) -gt $deadline) { throw "Timed out after $MaxSeconds s waiting for the test run." }
            $snap = Invoke-RestMethod -Uri "${base}?wait=$WaitSeconds" -TimeoutSec $requestTimeout
        } while ($snap.isRunning)
        $report = $snap.lastReport
    } else {
        $report = $data
    }
} catch {
    $detail = if ($_.ErrorDetails -and $_.ErrorDetails.Message) { " ($($_.ErrorDetails.Message))" } else { "" }
    Write-Error "DebugBridge test run failed: $($_.Exception.Message)$detail"
    exit 2
}

if ($Json) {
    $report | ConvertTo-Json -Depth 5
} else {
    foreach ($result in $report.results) {
        $tag = if ($result.passed) { 'PASS' } else { 'FAIL' }
        $color = if ($result.passed) { 'Green' } else { 'Red' }
        $msg = ($result.message -replace '\s+', ' ').Trim()
        Write-Host ("[{0}] {1} ({2:0.0}s) - {3}" -f $tag, $result.name, $result.durationSeconds, $msg) -ForegroundColor $color
    }
}
Write-Host ("{0}/{1} passed, {2} failed ({3:0.0}s)" -f $report.passed, $report.total, $report.failed, $report.durationSeconds)
if ($report.failed -gt 0) { exit 1 }

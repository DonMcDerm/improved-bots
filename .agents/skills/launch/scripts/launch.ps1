#Requires -Version 7.0
param(
    [switch]$Restart,
    [int]$TimeoutSeconds = 45,
    [string]$HealthUrl = "http://127.0.0.1:17777/health",
    [string]$StatusUrl = "http://127.0.0.1:17777/status",
    [string]$ScreenshotOnFail = ""
)

$ErrorActionPreference = "Stop"

function Resolve-PwshPath {
    $cmd = Get-Command pwsh -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($cmd -and $cmd.Source) { return $cmd.Source }
    $psHomeExe = Join-Path $PSHOME "pwsh.exe"
    if (Test-Path $psHomeExe) { return $psHomeExe }
    $candidates = @(
        "C:\Program Files\PowerShell\7\pwsh.exe",
        (Join-Path $env:LOCALAPPDATA "Microsoft\WindowsApps\pwsh.exe")
    )
    foreach ($c in $candidates) {
        if ($c -and (Test-Path $c)) { return $c }
    }
    throw "PowerShell 7 (pwsh.exe) is required but was not found."
}

$pwshPath = Resolve-PwshPath

if (-not (Get-Process -Name "steam" -ErrorAction SilentlyContinue)) {
    throw "Steam is not running. Start Steam before launching Barotrauma."
}

# Fast path: if already running and past the loading screen, return immediately without touching any interactive session.
if (-not $Restart) {
    try {
        $h = Invoke-RestMethod -Uri $HealthUrl -TimeoutSec 2
        if ($h.status -eq "ok") {
            $s = Invoke-RestMethod -Uri $StatusUrl -TimeoutSec 2
            if ($s -and -not $s.loadingScreenOpen) {
                $p = Get-Process Barotrauma -ErrorAction SilentlyContinue | Select-Object -First 1
                [PSCustomObject]@{
                    ready           = $true
                    elapsedSeconds  = 0.0
                    pid             = if ($p) { $p.Id } else { $null }
                    lastScreenState = "Ready"
                    actionsTaken    = @()
                    status          = $s
                } | ConvertTo-Json -Depth 4
                exit 0
            }
        }
    } catch {
        # Not ready yet; fall through to helper.
    }
}

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..\..")).Path
$bootstrapper = Join-Path $repoRoot "Tools\BaroWindowHelper\Ensure-BaroWindowHelper.ps1"
$dllPath = & $bootstrapper

if ([BaroWindowHelper.DesktopContext]::IsInteractiveDefaultDesktop()) {
    [BaroWindowHelper.BaroLauncher]::LaunchAndWaitJson(
        [bool]$Restart,
        $TimeoutSeconds,
        $HealthUrl,
        $StatusUrl,
        $ScreenshotOnFail
    )
    exit 0
}

# Isolated Window Station / Desktop: run a single interactive scheduled task that runs the entire BaroLauncher loop.
$tempScript = Join-Path $env:TEMP ("aiext_launch_" + [Guid]::NewGuid().ToString("N") + ".ps1")
$resultJson = Join-Path $env:TEMP ("aiext_launch_res_" + [Guid]::NewGuid().ToString("N") + ".json")
$taskName = "ImprovedBots_BaroLaunch_" + [Guid]::NewGuid().ToString("N").Substring(0, 8)

$runnerBody = @'
param(
    [string]$DllPath,
    [int]$RestartFlag,
    [int]$TimeoutSeconds,
    [string]$HealthUrl,
    [string]$StatusUrl,
    [string]$ScreenshotOnFail,
    [string]$ResultJson
)
$ErrorActionPreference = "Stop"
try {
    $dllDir = Split-Path -Parent $DllPath
    $alc = [System.Runtime.Loader.AssemblyLoadContext]::Default
    $loaded = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
    foreach ($a in [AppDomain]::CurrentDomain.GetAssemblies()) {
        $n = $a.GetName().Name
        if ($n) { [void]$loaded.Add($n) }
    }
    foreach ($dep in (Get-ChildItem -Path $dllDir -Filter "*.dll" -File | Where-Object { $_.Name -ne "BaroWindowHelper.dll" })) {
        $depName = [System.IO.Path]::GetFileNameWithoutExtension($dep.Name)
        if (-not $loaded.Contains($depName)) {
            [void]$alc.LoadFromAssemblyPath($dep.FullName)
            [void]$loaded.Add($depName)
        }
    }
    if (-not $loaded.Contains("BaroWindowHelper")) {
        [void]$alc.LoadFromAssemblyPath($DllPath)
    }

    $json = [BaroWindowHelper.BaroLauncher]::LaunchAndWaitJson(
        ($RestartFlag -ne 0),
        $TimeoutSeconds,
        $HealthUrl,
        $StatusUrl,
        $ScreenshotOnFail
    )
    $json | Set-Content -Path $ResultJson -Encoding UTF8
} catch {
    [PSCustomObject]@{
        ready           = $false
        elapsedSeconds  = 0.0
        pid             = $null
        lastScreenState = "TaskError"
        actionsTaken    = @()
        error           = $_.Exception.Message
    } | ConvertTo-Json -Depth 4 | Set-Content -Path $ResultJson -Encoding UTF8
}
'@

try {
    $runnerBody | Set-Content -Path $tempScript -Encoding UTF8
    $restartFlag = if ($Restart) { 1 } else { 0 }
    $arg = "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$tempScript`" -DllPath `"$dllPath`" -RestartFlag $restartFlag -TimeoutSeconds $TimeoutSeconds -HealthUrl `"$HealthUrl`" -StatusUrl `"$StatusUrl`" -ScreenshotOnFail `"$ScreenshotOnFail`" -ResultJson `"$resultJson`""
    $taskAction = New-ScheduledTaskAction -Execute $pwshPath -Argument $arg
    $principal = New-ScheduledTaskPrincipal -UserId ([System.Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive
    Register-ScheduledTask -TaskName $taskName -Action $taskAction -Principal $principal -Force | Out-Null
    Start-ScheduledTask -TaskName $taskName

    $maxWaitMs = ($TimeoutSeconds + 20) * 1000
    $waitedMs = 0
    while (-not (Test-Path $resultJson) -and $waitedMs -lt $maxWaitMs) {
        Start-Sleep -Milliseconds 250
        $waitedMs += 250
    }

    if (Test-Path $resultJson) {
        Get-Content -Path $resultJson -Raw
    } else {
        [PSCustomObject]@{
            ready           = $false
            elapsedSeconds  = [Math]::Round($waitedMs / 1000.0, 1)
            pid             = $null
            lastScreenState = "TaskTimeout"
            actionsTaken    = @()
            error           = "Interactive launch task timed out before writing result"
        } | ConvertTo-Json -Depth 4
    }
} finally {
    Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    Remove-Item $tempScript -Force -ErrorAction SilentlyContinue
    Remove-Item $resultJson -Force -ErrorAction SilentlyContinue
}

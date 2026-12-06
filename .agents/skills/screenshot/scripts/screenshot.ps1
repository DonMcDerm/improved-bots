#Requires -Version 7.0
param(
    [string]$OutPath = (Join-Path $env:TEMP "barotrauma_screenshot.png"),
    [switch]$NoFocus,
    [switch]$ClientOnly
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

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..\..\..")).Path
$bootstrapper = Join-Path $repoRoot "Tools\BaroWindowHelper\Ensure-BaroWindowHelper.ps1"
$dllPath = & $bootstrapper

if ([BaroWindowHelper.DesktopContext]::IsInteractiveDefaultDesktop()) {
    [BaroWindowHelper.WindowCapture]::CaptureToFileJson(
        $OutPath,
        (-not $NoFocus),
        [bool]$ClientOnly
    )
    exit 0
}

$tempScript = Join-Path $env:TEMP ("aiext_shot_" + [Guid]::NewGuid().ToString("N") + ".ps1")
$resultJson = Join-Path $env:TEMP ("aiext_shot_res_" + [Guid]::NewGuid().ToString("N") + ".json")
$taskName = "ImprovedBots_BaroShot_" + [Guid]::NewGuid().ToString("N").Substring(0, 8)

$runnerBody = @'
param(
    [string]$DllPath,
    [string]$OutPath,
    [int]$FocusWindow,
    [int]$ClientOnly,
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

    $json = [BaroWindowHelper.WindowCapture]::CaptureToFileJson(
        $OutPath,
        ($FocusWindow -ne 0),
        ($ClientOnly -ne 0)
    )
    $json | Set-Content -Path $ResultJson -Encoding UTF8
} catch {
    [PSCustomObject]@{
        captured = $false
        path     = $OutPath
        error    = $_.Exception.Message
    } | ConvertTo-Json | Set-Content -Path $ResultJson -Encoding UTF8
}
'@

try {
    $runnerBody | Set-Content -Path $tempScript -Encoding UTF8
    $focusFlag = if ($NoFocus) { 0 } else { 1 }
    $clientFlag = if ($ClientOnly) { 1 } else { 0 }
    $arg = "-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File `"$tempScript`" -DllPath `"$dllPath`" -OutPath `"$OutPath`" -FocusWindow $focusFlag -ClientOnly $clientFlag -ResultJson `"$resultJson`""
    $taskAction = New-ScheduledTaskAction -Execute $pwshPath -Argument $arg
    $principal = New-ScheduledTaskPrincipal -UserId ([System.Security.Principal.WindowsIdentity]::GetCurrent().Name) -LogonType Interactive
    Register-ScheduledTask -TaskName $taskName -Action $taskAction -Principal $principal -Force | Out-Null
    Start-ScheduledTask -TaskName $taskName

    for ($i = 0; $i -lt 40; $i++) {
        if (Test-Path $resultJson) { break }
        Start-Sleep -Milliseconds 250
    }

    if (Test-Path $resultJson) {
        Get-Content -Path $resultJson -Raw
    } else {
        [PSCustomObject]@{ captured = $false; error = "Interactive screenshot task timed out" } | ConvertTo-Json
    }
} finally {
    Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
    Unregister-ScheduledTask -TaskName $taskName -Confirm:$false -ErrorAction SilentlyContinue
    Remove-Item $tempScript -Force -ErrorAction SilentlyContinue
    Remove-Item $resultJson -Force -ErrorAction SilentlyContinue
}

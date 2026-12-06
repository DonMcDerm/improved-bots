#Requires -Version 7.0
$ErrorActionPreference = "Stop"

$helperDir = $PSScriptRoot
$csproj = Join-Path $helperDir "BaroWindowHelper.csproj"
$dllDir = Join-Path $helperDir "bin\Release\net8.0-windows10.0.19041.0\win-x64"
$dllPath = Join-Path $dllDir "BaroWindowHelper.dll"

$needsBuild = -not (Test-Path $dllPath)
if (-not $needsBuild) {
    $dllTime = (Get-Item $dllPath).LastWriteTimeUtc
    $sources = @($csproj) + (Get-ChildItem -Path $helperDir -Filter "*.cs" -File | ForEach-Object { $_.FullName })
    foreach ($src in $sources) {
        if ((Get-Item $src).LastWriteTimeUtc -gt $dllTime) {
            $needsBuild = $true
            break
        }
    }
}

if ($needsBuild) {
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
    $buildOutput = & dotnet build $csproj -c Release -v quiet --nologo 2>&1
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to build BaroWindowHelper.csproj:`n$($buildOutput -join "`n")"
    }
}

if (-not (Test-Path $dllPath)) {
    throw "BaroWindowHelper.dll not found at $dllPath"
}

$loadedNames = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
foreach ($asm in [AppDomain]::CurrentDomain.GetAssemblies()) {
    $n = $asm.GetName().Name
    if ($n) { [void]$loadedNames.Add($n) }
}

$alc = [System.Runtime.Loader.AssemblyLoadContext]::Default
foreach ($dep in (Get-ChildItem -Path $dllDir -Filter "*.dll" -File | Where-Object { $_.Name -ne "BaroWindowHelper.dll" })) {
    $depName = [System.IO.Path]::GetFileNameWithoutExtension($dep.Name)
    if (-not $loadedNames.Contains($depName)) {
        [void]$alc.LoadFromAssemblyPath($dep.FullName)
        [void]$loadedNames.Add($depName)
    }
}

if (-not $loadedNames.Contains("BaroWindowHelper")) {
    [void]$alc.LoadFromAssemblyPath($dllPath)
}

return $dllPath

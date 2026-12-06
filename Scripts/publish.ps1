#Requires -Version 7.0
param(
    [string]$Tag,
    [switch]$AllowPreRelease,
    [string]$ChangeNote,
    [ValidateSet('', 'public', 'friends', 'hidden', 'unlisted')]
    [string]$Visibility = '',
    [switch]$DryRun,
    [switch]$NoWatch
)

$ErrorActionPreference = "Stop"

function Invoke-Publish {
    param(
        [string]$RequestedTag,
        [switch]$AllowPreReleaseMode,
        [string]$CustomChangeNote,
        [string]$RequestedVisibility,
        [switch]$DryRunMode,
        [switch]$SkipWatch
    )

    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) {
        throw "GitHub CLI ('gh') is required to trigger the Steam Workshop publish workflow."
    }

    $targetTag = $RequestedTag
    if ([string]::IsNullOrWhiteSpace($targetTag)) {
        $releasesJson = gh release list --limit 30 --json tagName,isDraft,isPrerelease
        if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($releasesJson)) {
            throw "Failed to list GitHub releases via 'gh release list'."
        }

        $releases = @($releasesJson | ConvertFrom-Json)
        $nonDrafts = @($releases | Where-Object { -not $_.isDraft })
        $candidates = if ($AllowPreReleaseMode) {
            $nonDrafts
        } else {
            @($nonDrafts | Where-Object { -not $_.isPrerelease })
        }

        if ($candidates.Count -eq 0) {
            if (-not $AllowPreReleaseMode -and ($nonDrafts | Where-Object { $_.isPrerelease }).Count -gt 0) {
                throw "No stable GitHub release exists yet (only pre-releases found). Re-run with --allow-prerelease to publish a pre-release."
            }
            throw "No published GitHub releases found."
        }

        $targetTag = $candidates[0].tagName
    }

    $releaseJson = gh release view $targetTag --json tagName,isDraft,isPrerelease,url,assets
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($releaseJson)) {
        throw "Failed to inspect GitHub release '$targetTag'."
    }
    $release = $releaseJson | ConvertFrom-Json

    if ($release.isDraft) {
        throw "Release '$targetTag' is a draft and cannot be published to Steam Workshop."
    }
    if ($release.isPrerelease -and -not $AllowPreReleaseMode) {
        throw "Release '$targetTag' is a pre-release. Pass --allow-prerelease to publish it to Steam Workshop."
    }

    if ($targetTag -notmatch '^v?(\d+\.\d+\.\d+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?)$') {
        throw "Release tag '$targetTag' does not match SemVer X.Y.Z or X.Y.Z-prerelease."
    }
    $semver = $Matches[1]

    $assetNames = @($release.assets | ForEach-Object { $_.name })
    $expectedZip = "ImprovedBots-$semver.zip"
    if ($assetNames -notcontains $expectedZip) {
        throw "Release '$targetTag' is missing expected asset '$expectedZip'."
    }
    if ($assetNames -notcontains "SHA256SUMS.txt") {
        throw "Release '$targetTag' is missing expected asset 'SHA256SUMS.txt'."
    }

    $visMap = @{
        ''         = ''
        'public'   = '0'
        'friends'  = '1'
        'hidden'   = '2'
        'unlisted' = '3'
    }
    $visCode = $visMap[$RequestedVisibility]

    $ghArgs = @('workflow', 'run', 'publish-workshop.yml', '--ref', 'main', '-f', "tag=$targetTag")
    if (-not [string]::IsNullOrWhiteSpace($CustomChangeNote)) {
        $ghArgs += @('-f', "changenote=$CustomChangeNote")
    }
    if (-not [string]::IsNullOrWhiteSpace($visCode)) {
        $ghArgs += @('-f', "visibility=$visCode")
    }

    if ($DryRunMode) {
        $visDisplay = if ($RequestedVisibility) { "$RequestedVisibility ($visCode)" } else { "(unchanged)" }
        $noteDisplay = if ($CustomChangeNote) { $CustomChangeNote } else { "(GitHub Release notes)" }
        $cmdDisplay = "gh " + (($ghArgs | ForEach-Object { if ($_ -match '\s') { "`"$_`"" } else { $_ } }) -join ' ')

        Write-Host "Dry run summary:"
        Write-Host "  Target release tag:  $targetTag"
        Write-Host "  SemVer:              $semver"
        Write-Host "  Pre-release:         $($release.isPrerelease)"
        Write-Host "  Release URL:         $($release.url)"
        Write-Host "  Visibility:          $visDisplay"
        Write-Host "  Change note:         $noteDisplay"
        Write-Host "  Command to run:      $cmdDisplay"
        return
    }

    $dispatchTime = (Get-Date).ToUniversalTime().AddSeconds(-5)
    & gh @ghArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Failed to trigger 'publish-workshop.yml' workflow."
    }

    Write-Host "Triggered Steam Workshop publish workflow for '$targetTag'."

    if (-not $SkipWatch) {
        $runId = $null
        for ($i = 0; $i -lt 10; $i++) {
            $runsJson = gh run list --workflow=publish-workshop.yml --limit 5 --json databaseId,createdAt,url,event 2>$null
            if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($runsJson)) {
                $runs = @($runsJson | ConvertFrom-Json)
                $match = $runs | Where-Object {
                    $_.event -eq 'workflow_dispatch' -and ([DateTime]$_.createdAt).ToUniversalTime() -ge $dispatchTime
                } | Select-Object -First 1
                if ($match) {
                    $runId = $match.databaseId
                    Write-Host "Watching Publish Steam Workshop workflow: $($match.url)"
                    break
                }
            }
            Start-Sleep -Seconds 2
        }

        if ($runId) {
            gh run watch $runId --exit-status
            if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
        } else {
            Write-Warning "Publish workflow run did not appear within 20s. Check GitHub Actions manually."
        }
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    Invoke-Publish `
        -RequestedTag $Tag `
        -AllowPreReleaseMode:$AllowPreRelease `
        -CustomChangeNote $ChangeNote `
        -RequestedVisibility $Visibility `
        -DryRunMode:$DryRun `
        -SkipWatch:$NoWatch
}

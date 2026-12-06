#Requires -Version 7.0
param(
    [string]$Version,
    [switch]$PreRelease,
    [switch]$DryRun,
    [switch]$NoWatch
)

$ErrorActionPreference = "Stop"

function Parse-SemVer {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Text
    )

    if ($Text -notmatch '^v?(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$') {
        throw "Invalid semantic version '$Text'. Expected X.Y.Z or X.Y.Z-prerelease (e.g. 0.1.0 or 0.1.0-pre.1)."
    }

    $major = [int]$Matches[1]
    $minor = [int]$Matches[2]
    $patch = [int]$Matches[3]
    $pre = if ($Matches[4]) { $Matches[4] } else { $null }
    $normalized = if ($pre) { "$major.$minor.$patch-$pre" } else { "$major.$minor.$patch" }

    return [PSCustomObject]@{
        Major      = $major
        Minor      = $minor
        Patch      = $patch
        PreRelease = $pre
        Normalized = $normalized
    }
}

function Compare-SemVer {
    param(
        [Parameter(Mandatory = $true)]$A,
        [Parameter(Mandatory = $true)]$B
    )

    if ($A.Major -ne $B.Major) { return [Math]::Sign($A.Major - $B.Major) }
    if ($A.Minor -ne $B.Minor) { return [Math]::Sign($A.Minor - $B.Minor) }
    if ($A.Patch -ne $B.Patch) { return [Math]::Sign($A.Patch - $B.Patch) }

    $aHasPre = -not [string]::IsNullOrEmpty($A.PreRelease)
    $bHasPre = -not [string]::IsNullOrEmpty($B.PreRelease)

    if (-not $aHasPre -and -not $bHasPre) { return 0 }
    if (-not $aHasPre -and $bHasPre) { return 1 }
    if ($aHasPre -and -not $bHasPre) { return -1 }

    $aParts = $A.PreRelease -split '\.'
    $bParts = $B.PreRelease -split '\.'
    $count = [Math]::Min($aParts.Count, $bParts.Count)

    for ($i = 0; $i -lt $count; $i++) {
        $ap = $aParts[$i]
        $bp = $bParts[$i]
        if ($ap -eq $bp) { continue }

        $aNum = $ap -match '^\d+$'
        $bNum = $bp -match '^\d+$'

        if ($aNum -and $bNum) {
            $cmp = [Math]::Sign([int]$ap - [int]$bp)
            if ($cmp -ne 0) { return $cmp }
        } elseif ($aNum) {
            return -1
        } elseif ($bNum) {
            return 1
        } else {
            $cmp = [Math]::Sign([string]::CompareOrdinal($ap, $bp))
            if ($cmp -ne 0) { return $cmp }
        }
    }

    return [Math]::Sign($aParts.Count - $bParts.Count)
}

function Resolve-ReleaseVersion {
    param(
        [string[]]$ExistingTags = @(),
        [string]$RequestedVersion,
        [switch]$PreRelease
    )

    $latest = $null
    $latestTag = $null

    foreach ($tag in $ExistingTags) {
        if ([string]::IsNullOrWhiteSpace($tag)) { continue }
        $trimmed = $tag.Trim()
        if ($trimmed -notmatch '^v?(\d+)\.(\d+)\.(\d+)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$') { continue }

        $parsed = Parse-SemVer -Text $trimmed
        if ($null -eq $latest -or (Compare-SemVer -A $parsed -B $latest) -gt 0) {
            $latest = $parsed
            $latestTag = $trimmed
        }
    }

    if (-not [string]::IsNullOrWhiteSpace($RequestedVersion)) {
        $req = Parse-SemVer -Text $RequestedVersion.Trim()
        if ($PreRelease -and [string]::IsNullOrEmpty($req.PreRelease)) {
            $req = Parse-SemVer -Text "$($req.Normalized)-pre.1"
        }

        if ($null -ne $latest) {
            $cmp = Compare-SemVer -A $req -B $latest
            if ($cmp -lt 0) {
                throw "Version $($req.Normalized) is lower than the latest GitHub tag ($latestTag). Releases cannot go down."
            }
            if ($cmp -eq 0) {
                throw "Version $($req.Normalized) already exists on GitHub ($latestTag). Specify a higher version."
            }
        }

        return [PSCustomObject]@{
            Version      = $req.Normalized
            LatestTag    = $latestTag
            IsPreRelease = (-not [string]::IsNullOrEmpty($req.PreRelease))
        }
    }

    if ($PreRelease) {
        if ($null -eq $latest) {
            return [PSCustomObject]@{
                Version      = "0.1.0-pre.1"
                LatestTag    = $null
                IsPreRelease = $true
            }
        }

        if ([string]::IsNullOrEmpty($latest.PreRelease)) {
            return [PSCustomObject]@{
                Version      = "$($latest.Major).$($latest.Minor).$($latest.Patch + 1)-pre.1"
                LatestTag    = $latestTag
                IsPreRelease = $true
            }
        }

        $preParts = @($latest.PreRelease -split '\.')
        if ($preParts[-1] -match '^\d+$') {
            $preParts[-1] = ([int]$preParts[-1] + 1).ToString()
            $nextPre = $preParts -join '.'
        } else {
            $nextPre = "$($latest.PreRelease).1"
        }

        return [PSCustomObject]@{
            Version      = "$($latest.Major).$($latest.Minor).$($latest.Patch)-$nextPre"
            LatestTag    = $latestTag
            IsPreRelease = $true
        }
    }

    if ($null -eq $latest) {
        return [PSCustomObject]@{
            Version      = "0.1.0"
            LatestTag    = $null
            IsPreRelease = $false
        }
    }

    if (-not [string]::IsNullOrEmpty($latest.PreRelease)) {
        return [PSCustomObject]@{
            Version      = "$($latest.Major).$($latest.Minor).$($latest.Patch)"
            LatestTag    = $latestTag
            IsPreRelease = $false
        }
    }

    return [PSCustomObject]@{
        Version      = "$($latest.Major).$($latest.Minor).$($latest.Patch + 1)"
        LatestTag    = $latestTag
        IsPreRelease = $false
    }
}

function Invoke-Release {
    param(
        [string]$RequestedVersion,
        [switch]$PreReleaseMode,
        [switch]$DryRunMode,
        [switch]$SkipWatch
    )

    Push-Location (Join-Path $PSScriptRoot "..")
    try {
        $branch = (git rev-parse --abbrev-ref HEAD).Trim()
        if ($LASTEXITCODE -ne 0) { throw "Failed to determine current git branch." }
        if ($branch -ne "main") {
            throw "Releases must be created from 'main' (currently on '$branch')."
        }

        $dirty = git status --porcelain
        if ($LASTEXITCODE -ne 0) { throw "Failed to check git working tree status." }
        if ($dirty) {
            if ($DryRunMode) {
                Write-Warning "Working tree has uncommitted changes (allowed in --dry-run, but must be clean to release)."
            } else {
                throw "Working tree is not clean. Commit or stash changes before releasing."
            }
        }

        git fetch origin main --tags --quiet
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to fetch 'origin main' and tags from GitHub."
        }

        $counts = (git rev-list --left-right --count origin/main...HEAD).Trim()
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to compare local 'main' against 'origin/main'."
        }
        $parts = $counts -split '\s+'
        $behind = [int]$parts[0]
        $ahead = [int]$parts[1]
        if ($behind -gt 0) {
            throw "Local main is behind origin/main by $behind commit(s). Pull or rebase before releasing."
        }

        $remoteLines = git ls-remote --tags --refs origin
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to list remote tags from origin."
        }

        $remoteTags = @()
        foreach ($line in $remoteLines) {
            if ($line -match '\trefs/tags/(.+)$') {
                $remoteTags += $Matches[1]
            }
        }

        $resolved = Resolve-ReleaseVersion -ExistingTags $remoteTags -RequestedVersion $RequestedVersion -PreRelease:$PreReleaseMode
        $nextVersion = $resolved.Version
        $latestTagDisplay = if ($resolved.LatestTag) { $resolved.LatestTag } else { "(none)" }
        $releaseType = if ($resolved.IsPreRelease) { "pre-release" } else { "stable" }

        $null = git rev-parse -q --verify "refs/tags/$nextVersion" 2>$null
        if ($LASTEXITCODE -eq 0) {
            throw "Tag '$nextVersion' already exists locally."
        }

        $shortSha = (git rev-parse --short HEAD).Trim()
        if ($LASTEXITCODE -ne 0) { throw "Failed to resolve HEAD commit SHA." }

        if ($DryRunMode) {
            Write-Host "Dry run summary:"
            Write-Host "  Target commit:           $shortSha (main)"
            Write-Host "  Unpushed commits:        $ahead"
            Write-Host "  Latest GitHub tag:       $latestTagDisplay"
            Write-Host "  Next release version:    $nextVersion"
            Write-Host "  Release type:            $releaseType"
            Write-Host "  Actions that would run:  git tag -a $nextVersion -m `"Release $nextVersion`" && git push --atomic origin main $nextVersion"
            return
        }

        git tag -a $nextVersion -m "Release $nextVersion"
        if ($LASTEXITCODE -ne 0) {
            throw "Failed to create tag '$nextVersion'."
        }

        git push --atomic origin main $nextVersion
        if ($LASTEXITCODE -ne 0) {
            git tag -d $nextVersion | Out-Null
            throw "Failed to push main and tag '$nextVersion' to origin. Local tag was rolled back."
        }

        Write-Host "Pushed tag '$nextVersion' ($shortSha) to origin."

        if (-not $SkipWatch -and (Get-Command gh -ErrorAction SilentlyContinue)) {
            $runId = $null
            for ($i = 0; $i -lt 10; $i++) {
                $runsJson = gh run list --workflow=release.yml --limit 5 --json databaseId,headBranch,url 2>$null
                if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($runsJson)) {
                    $runs = $runsJson | ConvertFrom-Json
                    $match = $runs | Where-Object { $_.headBranch -eq $nextVersion } | Select-Object -First 1
                    if ($match) {
                        $runId = $match.databaseId
                        Write-Host "Watching Release workflow: $($match.url)"
                        break
                    }
                }
                Start-Sleep -Seconds 2
            }

            if ($runId) {
                gh run watch $runId --exit-status
                if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
            } else {
                Write-Warning "Release workflow run did not appear within 20s. Check GitHub Actions manually."
            }
        }

        Write-Host "Release URL: https://github.com/cuisinart-one/improved-bots/releases/tag/$nextVersion"
    } finally {
        Pop-Location
    }
}

if ($MyInvocation.InvocationName -ne '.') {
    Invoke-Release -RequestedVersion $Version -PreReleaseMode:$PreRelease -DryRunMode:$DryRun -SkipWatch:$NoWatch
}

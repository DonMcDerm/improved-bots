#Requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Extract', 'ConvertToBBCode')]
    [string]$Mode = 'Extract',

    [string]$Version = '',

    [string]$Tag = '',

    [string]$ChangelogPath = (Join-Path $PSScriptRoot '..\CHANGELOG.md'),

    [string]$PrevTag = '',

    [string]$Repo = 'cuisinart0/improved-bots',

    [ValidateSet('markdown', 'bbcode')]
    [string]$Format = 'markdown',

    [string]$InputPath = '',

    [string]$InputText = '',

    [string]$OutputPath = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Convert-InlineMarkdownToBBCode {
    param([string]$Text)

    if ([string]::IsNullOrEmpty($Text)) {
        return $Text
    }

    # Markdown links: [text](https://...)
    $result = [regex]::Replace(
        $Text,
        '\[([^\]]+)\]\((https?://[^)\s]+)\)',
        '[url=$2]$1[/url]'
    )

    # Inline code: `code` -> [b]code[/b] (Steam Workshop has no inline code tag)
    $result = [regex]::Replace(
        $result,
        '`([^`\r\n]+)`',
        '[b]$1[/b]'
    )

    # Bold: **text** -> [b]text[/b]
    $result = [regex]::Replace(
        $result,
        '\*\*([^*\r\n]+)\*\*',
        '[b]$1[/b]'
    )

    # Italic: *text* -> [i]text[/i] (skip ** and existing [*])
    $result = [regex]::Replace(
        $result,
        '(?<!\*|\[)\*(?!\*|\])([^*\r\n]+?)(?<!\*)\*(?!\*)',
        '[i]$1[/i]'
    )

    return $result
}

function Convert-MarkdownToSteamBBCode {
    param([string]$Markdown)

    if ([string]::IsNullOrWhiteSpace($Markdown)) {
        return ''
    }

    $normalized = $Markdown -replace "`r`n", "`n" -replace "`r", "`n"
    $lines = $normalized -split "`n"
    $out = [System.Collections.Generic.List[string]]::new()

    $state = @{ ListType = $null }
    $inCodeBlock = $false

    function Close-ListIfOpen {
        if ($state.ListType) {
            $out.Add("[/$($state.ListType)]")
            $state.ListType = $null
        }
    }

    foreach ($line in $lines) {
        if ($line -match '^\s*```') {
            Close-ListIfOpen
            if (-not $inCodeBlock) {
                $out.Add('[code]')
                $inCodeBlock = $true
            }
            else {
                $out.Add('[/code]')
                $inCodeBlock = $false
            }
            continue
        }

        if ($inCodeBlock) {
            $out.Add($line)
            continue
        }

        if ($line -match '^\s*###\s+(.+?)\s*$') {
            Close-ListIfOpen
            $out.Add("[h3]$(Convert-InlineMarkdownToBBCode $Matches[1])[/h3]")
            continue
        }

        if ($line -match '^\s*##\s+(.+?)\s*$') {
            Close-ListIfOpen
            $out.Add("[h2]$(Convert-InlineMarkdownToBBCode $Matches[1])[/h2]")
            continue
        }

        if ($line -match '^\s*#\s+(.+?)\s*$') {
            Close-ListIfOpen
            $out.Add("[h1]$(Convert-InlineMarkdownToBBCode $Matches[1])[/h1]")
            continue
        }

        if ($line -match '^\s*(---|___|\*\*\*)\s*$') {
            Close-ListIfOpen
            $out.Add('[hr][/hr]')
            continue
        }

        if ($line -match '^\s*[-*+]\s+(.+?)\s*$') {
            if ($state.ListType -ne 'list') {
                Close-ListIfOpen
                $out.Add('[list]')
                $state.ListType = 'list'
            }
            $out.Add("[*]$(Convert-InlineMarkdownToBBCode $Matches[1])")
            continue
        }

        if ($line -match '^\s*\d+\.\s+(.+?)\s*$') {
            if ($state.ListType -ne 'olist') {
                Close-ListIfOpen
                $out.Add('[olist]')
                $state.ListType = 'olist'
            }
            $out.Add("[*]$(Convert-InlineMarkdownToBBCode $Matches[1])")
            continue
        }

        Close-ListIfOpen
        if ([string]::IsNullOrWhiteSpace($line)) {
            $out.Add('')
        }
        else {
            $out.Add((Convert-InlineMarkdownToBBCode $line))
        }
    }

    Close-ListIfOpen
    if ($inCodeBlock) {
        $out.Add('[/code]')
    }

    return (($out -join "`n").Trim())
}

function Get-PreviousGitTag {
    param([string]$CurrentTag)

    $tags = @(git tag --sort=-version:refname 2>$null | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
    if ($tags.Count -eq 0) {
        return ''
    }

    if (-not [string]::IsNullOrWhiteSpace($CurrentTag)) {
        $idx = [array]::IndexOf($tags, $CurrentTag)
        if ($idx -ge 0) {
            if ($idx + 1 -lt $tags.Count) {
                return $tags[$idx + 1]
            }
            return ''
        }
    }

    return $tags[0]
}

function Get-SectionFromChangelog {
    param(
        [string]$Path,
        [string]$TargetVersion
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return $null
    }

    $content = Get-Content -LiteralPath $Path -Raw -Encoding UTF8
    $lines = ($content -replace "`r`n", "`n" -replace "`r", "`n") -split "`n"

    $capturing = $false
    $captured = [System.Collections.Generic.List[string]]::new()

    foreach ($line in $lines) {
        if ($line -match '^##\s+\[([^\]]+)\]') {
            $sectionVer = $Matches[1]
            if ($capturing) {
                break
            }
            if ($sectionVer.Equals($TargetVersion, [System.StringComparison]::OrdinalIgnoreCase)) {
                $capturing = $true
                continue
            }
        }
        elseif ($capturing) {
            if ($line -match '^\[[^\]]+\]:\s+https?://') {
                break
            }
            $captured.Add($line)
        }
    }

    if (-not $capturing) {
        return $null
    }

    $body = ($captured -join "`n").Trim()
    if ([string]::IsNullOrWhiteSpace($body)) {
        return $null
    }

    return $body
}

function Get-FallbackGitLogNotes {
    param(
        [string]$CurrentTag,
        [string]$PreviousTag
    )

    $endRef = 'HEAD'
    if (-not [string]::IsNullOrWhiteSpace($CurrentTag)) {
        $null = git rev-parse --verify "refs/tags/$CurrentTag" 2>$null
        if ($LASTEXITCODE -eq 0) {
            $endRef = $CurrentTag
        }
    }

    $range = if ([string]::IsNullOrWhiteSpace($PreviousTag)) { $endRef } else { "$PreviousTag..$endRef" }
    $commits = @(git log $range --no-merges --pretty=format:"%s (%h)" 2>$null | Where-Object { -not [string]::IsNullOrWhiteSpace($_) })

    if ($commits.Count -eq 0) {
        return "Maintenance and stability improvements."
    }

    $added = [System.Collections.Generic.List[string]]::new()
    $fixed = [System.Collections.Generic.List[string]]::new()
    $changed = [System.Collections.Generic.List[string]]::new()
    $other = [System.Collections.Generic.List[string]]::new()

    foreach ($commit in $commits) {
        if ($commit -match '^feat(\([^)]+\))?:\s*(.+)$') {
            $added.Add("- $($Matches[2])")
        }
        elseif ($commit -match '^fix(\([^)]+\))?:\s*(.+)$') {
            $fixed.Add("- $($Matches[2])")
        }
        elseif ($commit -match '^(perf|refactor|docs|chore|build|ci|test)(\([^)]+\))?:\s*(.+)$') {
            $changed.Add("- $($Matches[3])")
        }
        else {
            $other.Add("- $commit")
        }
    }

    $sections = [System.Collections.Generic.List[string]]::new()
    if ($added.Count -gt 0) {
        $sections.Add("### Added`n" + ($added -join "`n"))
    }
    if ($fixed.Count -gt 0) {
        $sections.Add("### Fixed`n" + ($fixed -join "`n"))
    }
    if ($changed.Count -gt 0) {
        $sections.Add("### Changed`n" + ($changed -join "`n"))
    }
    if ($other.Count -gt 0) {
        $sections.Add("### Changes`n" + ($other -join "`n"))
    }

    return ($sections -join "`n`n")
}

$outputText = ''

if ($Mode -eq 'ConvertToBBCode') {
    $rawInput = if (-not [string]::IsNullOrEmpty($InputText)) {
        $InputText
    }
    elseif (-not [string]::IsNullOrWhiteSpace($InputPath)) {
        Get-Content -LiteralPath $InputPath -Raw -Encoding UTF8
    }
    else {
        [Console]::In.ReadToEnd()
    }

    $outputText = Convert-MarkdownToSteamBBCode -Markdown $rawInput
}
else {
    $resolvedVersion = if (-not [string]::IsNullOrWhiteSpace($Version)) {
        $Version.TrimStart('v')
    }
    elseif (-not [string]::IsNullOrWhiteSpace($Tag)) {
        $Tag.TrimStart('v')
    }
    else {
        'Unreleased'
    }

    $resolvedTag = if (-not [string]::IsNullOrWhiteSpace($Tag)) { $Tag } else { $resolvedVersion }
    $resolvedPrevTag = if (-not [string]::IsNullOrWhiteSpace($PrevTag)) { $PrevTag } else { Get-PreviousGitTag -CurrentTag $resolvedTag }

    $notes = Get-SectionFromChangelog -Path $ChangelogPath -TargetVersion $resolvedVersion
    if ([string]::IsNullOrWhiteSpace($notes)) {
        $notes = Get-FallbackGitLogNotes -CurrentTag $resolvedTag -PreviousTag $resolvedPrevTag
    }

    if (-not [string]::IsNullOrWhiteSpace($resolvedPrevTag) -and
        -not [string]::IsNullOrWhiteSpace($resolvedTag) -and
        -not $resolvedVersion.Equals('Unreleased', [System.StringComparison]::OrdinalIgnoreCase)) {
        $notes = "$notes`n`n**Full Changelog**: https://github.com/$Repo/compare/$resolvedPrevTag...$resolvedTag"
    }

    $outputText = if ($Format -eq 'bbcode') {
        Convert-MarkdownToSteamBBCode -Markdown $notes
    }
    else {
        $notes.Trim()
    }
}

if (-not [string]::IsNullOrWhiteSpace($OutputPath)) {
    $parent = Split-Path -Path $OutputPath -Parent
    if (-not [string]::IsNullOrWhiteSpace($parent) -and -not (Test-Path -LiteralPath $parent)) {
        New-Item -ItemType Directory -Path $parent -Force | Out-Null
    }
    [System.IO.File]::WriteAllText($OutputPath, $outputText, [System.Text.UTF8Encoding]::new($false))
}
else {
    Write-Output $outputText
}

<#
.SYNOPSIS
  Compute the next release version + changelog delta for the rolling-release workflow.
  Playbook: .github/workflows/release.yml (only caller - not meant to be run by hand,
  though it's safe to dry-run locally with -DryRun).

.DESCRIPTION
  Every push to master is a release. This script:
    1. Looks up the previous published release (plain REST GET - releases/latest is public
       on a public repo, no auth needed, which also sidesteps a gh-CLI-specific "Bad
       credentials" 401 seen in CI even with a token that ncipollo/release-action accepts
       fine for the actual publish) to find its version and the "changelog-through:N"
       marker embedded (as an HTML comment) in its body.
    2. Parses Overview.html's at-a-glance tables for every #N entry (description, tag),
       and picks out the ones numbered higher than the previous release's marker.
    3. Computes the next version (2.1, 2.2, ... - seeds at 2.1 if there's no prior release),
       unless MainWindow's legacyVersion declares a HIGHER one, which is how a major bump
       (2.41 -> 3.0) is expressed - see the block itself.
    4. Writes release notes (Markdown) listing the new entries, ending with the new
       "changelog-through:N" marker for the *next* run to read back. If docs\release-notes\<version>.md
       exists it is spliced in ahead of that list, which is how a release says what it MEANS rather
       than only what changed - see the block itself. No such file is the normal case and changes
       nothing about the output.
    5. Stamps the TOC "ver" column in Overview.html for those newly-included entries.
  Does not commit/push - the workflow does that as a separate step so it can also embed
  BuildInfo.cs first.

.PARAMETER Repo
  GitHub "owner/repo" to look up the previous release against.

.PARAMETER Html
  Path to Overview.html (repo root by default).

.PARAMETER NotesOut
  Path to write the release-notes Markdown to.

.PARAMETER DryRun
  Skip the gh api lookup (assume no previous release / previousThrough=0) and skip
  writing to Overview.html - just print what would happen. For local testing.
#>
[CmdletBinding()]
param(
    [string]$Repo = 'ioSenderCNC/ioSender',
    [string]$Html = 'Overview.html',
    [string]$NotesOut = 'release-notes.md',
    [switch]$DryRun
)

$ErrorActionPreference = 'Stop'

function Fail($m) { Write-Host "ERROR: $m" -ForegroundColor Red; exit 1 }

# --- 1. Previous release: version + changelog-through marker ---------------
$prevVersion = $null
$previousThrough = 0
if (-not $DryRun) {
    try { [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12 } catch { }
    try {
        # Authenticated when GH_TOKEN is set (always true in the CI workflow) - an unauthenticated
        # call shares the runner IP's public 60/hr rate limit with everything else GitHub-side that
        # box does, and a 403 there previously got silently swallowed as "no previous release",
        # seeding version 2.1 and colliding with the real (long-published) v2.1 tag at publish time
        # (422 already_exists) - confirmed in CI 2026-07-23. An authenticated call gets 5000/hr.
        # Strip to visible-ASCII (0x21-0x7E) before use: a first attempt building "Bearer $env:GH_TOKEN"
        # verbatim tripped .NET's "Request headers must contain only ASCII characters" in CI's pwsh 7
        # even though the identical pattern works fine locally in Windows PowerShell - something in how
        # the secret round-trips through the workflow's env: block apparently isn't pure ASCII, and this
        # sidesteps needing to know exactly what without exposing the secret to find out.
        $headers = @{ 'User-Agent' = 'ioSender-cut-release' }
        if ($env:GH_TOKEN) {
            $cleanToken = [regex]::Replace($env:GH_TOKEN, '[^\x21-\x7E]', '')
            $headers['Authorization'] = "Bearer $cleanToken"
        }
        $prev = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases/latest" -Headers $headers
        $tag = $prev.tag_name -replace '^v', ''
        # Only trust it as a real version if it's "major.minor" - guards against the old
        # unversioned rolling "latest" release (tag literally "latest") still being the
        # newest release the very first time this runs.
        if ($tag -match '^\d+\.\d+$') {
            $prevVersion = $tag
            $m = [regex]::Match($prev.body, 'changelog-through:(\d+)')
            if ($m.Success) { $previousThrough = [int]$m.Groups[1].Value }
        } else {
            Write-Host "Previous release tag '$($prev.tag_name)' isn't a version (probably the old rolling 'latest') - treating as no previous release." -ForegroundColor Yellow
        }
    } catch {
        # A 404 (no releases yet) is an expected outcome, not a bug - the very first run hits this.
        # Anything else (rate limit, timeout, ...) must NOT be treated as "no previous release" -
        # silently guessing here seeds a version that can collide with (or worse, silently
        # UNDERCOUNT below) real release history. Fail loudly instead; the workflow step just
        # reruns cleanly on the next push.
        if ($_.Exception.Response -and [int]$_.Exception.Response.StatusCode -eq 404) {
            Write-Host "No previous release found (expected on the very first run)." -ForegroundColor Yellow
        } else {
            Fail "releases/latest lookup failed unexpectedly: $($_.Exception.Message) - refusing to guess a version. Rerun."
        }
    }
}

# --- 2. Next version ---------------------------------------------------------
# The default is minor+1 off the last published release, which is the rolling model: every push to
# master is a release and nobody has to remember to bump anything.
#
# That alone CANNOT express a major bump. On 2026-10-28 the operator's call was that what leaves V2
# is 3.0, not 2.42 - and with v2.41 published, this block could only ever compute 2.42, so a push
# carrying a 3.0 binary would have been cut and tagged "2.41 + 1".
#
# So MainWindow's legacyVersion gets a vote: if it is HIGHER than the rolling number, it wins. That
# is the same constant beta-release.yml reads to stamp a beta, so the beta a change was tested under
# and the release it ships as cannot drift apart. It is deliberately one-directional - legacyVersion
# can only push the version UP, never hold it back - so it self-heals: once 3.0 is published, the
# rolling number becomes 3.1, which outranks a legacyVersion still reading "3.0", and the normal
# behaviour resumes with nothing to clean up.
if ($prevVersion) {
    $parts = $prevVersion.Split('.')
    $newVersion = "$($parts[0]).$([int]$parts[1] + 1)"
} else {
    $newVersion = '2.1'   # seed - first versioned release
}

$mwPath = Join-Path (Split-Path $PSScriptRoot -Parent) 'ioSender XL\ioSender XL\MainWindow.xaml.cs'
if (Test-Path $mwPath) {
    $m = [regex]::Match([System.IO.File]::ReadAllText($mwPath), 'legacyVersion\s*=\s*"([^"]+)"')
    if ($m.Success) {
        $declared = $m.Groups[1].Value
        # Same per-component integer compare the app's own CompareVersions uses, so "3.0" vs "2.42"
        # is [3,0] vs [2,42] and the major wins - never a string compare, which would read "3.0"
        # as lower than "2.42" on the second character.
        function Compare-Ver($a, $b) {
            $pa = @($a.Split('.') | ForEach-Object { $n = 0; [void][int]::TryParse($_, [ref]$n); $n })
            $pb = @($b.Split('.') | ForEach-Object { $n = 0; [void][int]::TryParse($_, [ref]$n); $n })
            for ($i = 0; $i -lt [Math]::Max($pa.Count, $pb.Count); $i++) {
                $va = if ($i -lt $pa.Count) { $pa[$i] } else { 0 }
                $vb = if ($i -lt $pb.Count) { $pb[$i] } else { 0 }
                if ($va -ne $vb) { return $va - $vb }
            }
            return 0
        }
        if ((Compare-Ver $declared $newVersion) -gt 0) {
            Write-Host "legacyVersion ($declared) outranks the rolling next version ($newVersion) - cutting $declared." -ForegroundColor Cyan
            $newVersion = $declared
        }
    } else {
        Write-Host "WARN: legacyVersion not found in MainWindow.xaml.cs - a major bump declared there would be missed." -ForegroundColor Yellow
    }
}

# --- 3. Parse Overview.html: TOC rows are the authoritative "which entries exist" list -----
# (every entry gets a TOC row; a handful have no at-a-glance summary row, e.g. #38-40 -
# those still need to be picked up for TOC version-stamping even without a description).
$content = [System.IO.File]::ReadAllText($Html)
$tocRe = '<tr><td class="n">(\d+)</td><td><a href="#pr\1">(.*?)</a></td>'
$entries = @{}
foreach ($m in [regex]::Matches($content, $tocRe)) {
    $n = [int]$m.Groups[1].Value
    $entries[$n] = [PSCustomObject]@{ N = $n; Tag = 'CHG'; Desc = $m.Groups[2].Value }
}
if ($entries.Count -eq 0) { Fail "no TOC rows found in $Html - wrong file or format changed?" }
$currentMax = ($entries.Keys | Measure-Object -Maximum).Maximum

# Enrich with the at-a-glance row's tag (NEW/CHG/FIX) and fuller description, where one exists.
$glanceRe = '<tr><td>(.*?)</td><td class="tag"><span class="t-(\w+)">\w+</span></td><td class="prs"><a href="#pr(\d+)">\3</a></td></tr>'
foreach ($m in [regex]::Matches($content, $glanceRe)) {
    $n = [int]$m.Groups[3].Value
    if ($entries.ContainsKey($n)) {
        $entries[$n].Tag = $m.Groups[2].Value.ToUpper()
        $entries[$n].Desc = $m.Groups[1].Value
    }
}

# @(...) forces an array even for a single match - a bare pipeline result for exactly one
# item is a lone PSCustomObject, whose .Count is $null, which made "-gt 0" guards below
# silently false for single-entry releases (a real bug that shipped and bit #156/#157).
$newEntries = @($entries.Values | Where-Object { $_.N -gt $previousThrough } | Sort-Object N)

# --- 4. Release notes --------------------------------------------------------
# The install command is pinned to THIS release's own tag (-Tag $newVersion), not a bare
# "install latest" - a release's own notes page should stay reproducible even after newer
# versions ship, not silently start installing something else. Was a generic "irm | iex" one-
# liner with no way to specify a version at all (confirmed via a user report 2026-07-25 trying
# to install 2.26 from its own release page) - also fixed the syntax while at it: "iex -Tag ..."
# binds -Tag to Invoke-Expression itself (which has no such parameter) and throws, confirmed by
# testing both forms locally; the scriptblock-invocation form is the one that actually forwards
# parameters into the piped script (matches what MainWindow.xaml.cs's own LaunchInstaller already
# uses internally for Check for Updates/Roll back).
$lines = @("## ioSender $newVersion", "")
$lines += "### Install / update"
# The one-liner is PowerShell syntax and CANNOT be pasted into cmd.exe - "&" is CMD's own command
# separator, so it dies with "& was unexpected at this time" before anything else is parsed. This
# said "Run from CMD or PowerShell" for every release until a user hit exactly that (2026-08-10).
# The CMD form wraps it in powershell -Command and uses SINGLE quotes for the tag: nesting double
# quotes inside the double-quoted -Command argument is what breaks it. Both forms tested in a real
# cmd.exe before being written here.
$lines += "**PowerShell:**"
$lines += '```'
$lines += "& ([scriptblock]::Create((irm https://raw.githubusercontent.com/$Repo/master/install.ps1))) -Tag `"$newVersion`""
$lines += '```'
$lines += "**Command Prompt (cmd.exe):**"
$lines += '```'
$lines += "powershell -NoProfile -ExecutionPolicy Bypass -Command `"& ([scriptblock]::Create((irm https://raw.githubusercontent.com/$Repo/master/install.ps1))) -Tag '$newVersion'`""
$lines += '```'
$lines += ""

# --- 4a. A hand-written narrative for this version, if one is tracked -------------------------
# The generator can say WHAT changed; it cannot say what a release MEANS. That is tolerable for an
# ordinary minor cut of two or three entries and useless for a big one: 3.0 carries 203 entries
# (#218-#420), the first major bump in the project's history, and a flat numeric list gives the
# machine engine becoming a portable .NET 8 library (#218) exactly the same visual weight as a
# mojibake'd degree sign in a readout (#361). So docs\release-notes\<version>.md, if it exists, is
# spliced in ahead of the list.
#
# ABSENT IS THE NORMAL CASE, and it must cost nothing: with no such file this emits byte-for-byte
# what it always has, the "All changes" heading included. An ordinary cut neither needs a narrative
# nor should start sprouting an empty section inviting one.
#
# An EMPTY file counts as absent for the same reason - whitespace is not a narrative, and a file
# someone created to fill in later should not silently retitle the list and then say nothing.
$narrativePath = Join-Path (Split-Path $PSScriptRoot -Parent) "docs\release-notes\$newVersion.md"
$narrative = ''
if (Test-Path $narrativePath) { $narrative = ([System.IO.File]::ReadAllText($narrativePath)).Trim() }
if ($narrative) {
    $lines += $narrative
    $lines += ""
    # Only with a narrative above it does the generated list need naming - it is no longer the
    # whole body, and unlabelled it would read as a continuation of the prose.
    $lines += "### All changes in this release"
    $lines += ""
    Write-Host "Narrative: spliced docs\release-notes\$newVersion.md ($($narrative.Length) chars)." -ForegroundColor Cyan
} else {
    Write-Host "Narrative: none (no docs\release-notes\$newVersion.md) - the generated list is the whole body." -ForegroundColor DarkGray
}

if ($newEntries.Count -eq 0) {
    $lines += "No changelog entries in this build."
} else {
    foreach ($e in $newEntries) {
        # Strip inner HTML tags for a plain-text release note line.
        $plain = [regex]::Replace($e.Desc, '<[^>]+>', '')
        $lines += "- **[$($e.Tag)] #$($e.N)** $plain"
    }
}
$lines += ""

# Link to the GitHub Pages copy, NOT the repo blob view. github.com/<repo>/blob/master/Overview.html
# serves 880KB of HTML *source* in a code viewer - readable only as markup, and the
# #features-and-fixes anchor is meaningless there. Pages serves it as text/html, so it renders as
# the actual document and the anchor lands on the changelog. raw.githubusercontent.com is no good
# either (text/plain), and attaching the file as a release asset downloads it instead of opening it.
#
# The Pages host is the owner lowercased - github.io hostnames are case-folded - while the path
# segment keeps the repo's own casing, and the FILE is lowercase overview.html (see the publish
# step in .github/workflows/release.yml, which is what keeps this URL from going stale).
#
# This used to live inside the "$newEntries.Count -eq 0" branch, which meant the link appeared only
# on the rare release that shipped NO changelog entries - i.e. it was missing from essentially every
# real release. It is unconditional now.
#
# Note for anyone tempted: the link cannot be made to open in a new tab. GitHub sanitizes release
# body markdown and strips target attributes, so raw <a target="_blank"> gets scrubbed. Ctrl+click
# or middle-click is the reader's only route, and that's fine.
$owner, $repoName = $Repo -split '/', 2
$overviewUrl = "https://$($owner.ToLowerInvariant()).github.io/$repoName/overview.html#features-and-fixes"
$lines += "Full changelog and feature documentation: [**Overview**]($overviewUrl) (opens in your browser; Ctrl+click for a new tab)"
$lines += ""
$lines += "<!-- changelog-through:$currentMax -->"
$notes = ($lines -join "`n")
[System.IO.File]::WriteAllText($NotesOut, $notes)

$prevLabel = if ($prevVersion) { $prevVersion } else { '<none>' }
Write-Host "Version: $newVersion  (previous: $prevLabel, through #$previousThrough -> #$currentMax, $($newEntries.Count) new entries)" -ForegroundColor Green

# --- 5. Insert a "Version N.N" subheader row above the first new entry -----
if (-not $DryRun -and $newEntries.Count -gt 0) {
    $firstN = ($newEntries | Sort-Object N | Select-Object -First 1).N
    $marker = "<tr><td class=""n"">$firstN</td>"
    if ($content.Contains($marker)) {
        # Drop the "pending" placeholder header before inserting the real one. Entries that are
        # merged but unreleased sit under a `ver-hdr pending` row (added by add-changelog-entry.ps1)
        # so the TOC never implies they shipped in the version above them - which is exactly what
        # went wrong before this existed: #218-#268 sat under "Version 2.41", a release that
        # actually stopped at #217, so 51 unreleased entries read as shipped.
        #
        # Removing it here is not optional: the pending row sits immediately above $firstN, the same
        # place the real header goes, so skipping this leaves BOTH stacked on the released version.
        # add-changelog-entry.ps1 recreates a fresh pending row for the next entry added after this
        # release, which is what stops the mislabelling from creeping back in a version or two.
        $pendingRe = '<tr class="ver-hdr pending" id="pending"><td colspan="3">[^<]*</td></tr>\r?\n?'
        $content = [regex]::Replace($content, $pendingRe, '')
        $hdr = "<tr class=""ver-hdr""><td colspan=""3"">Version $newVersion</td></tr>`n"
        $content = $content.Replace($marker, $hdr + $marker)
        [System.IO.File]::WriteAllText($Html, $content)
    } else {
        Write-Host "WARN: no TOC row found for #$firstN - version subheader not inserted" -ForegroundColor Yellow
    }
}

# --- outputs for the workflow ------------------------------------------------
if ($env:GITHUB_OUTPUT) {
    Add-Content $env:GITHUB_OUTPUT "version=$newVersion"
    Add-Content $env:GITHUB_OUTPUT "notesFile=$NotesOut"
    Add-Content $env:GITHUB_OUTPUT "hasChanges=$(($newEntries.Count -gt 0).ToString().ToLower())"
}

# Raises DualNet's version, commits it and pushes it, ready for scripts\release.ps1:
#
#   scripts\bump-version.ps1                     0.8.0 -> 0.8.1
#   scripts\bump-version.ps1 -Version 0.9.0      a specific, higher version
#   scripts\bump-version.ps1 -Message 'fixes'    the commit says "DualNet 0.8.1: fixes"
#
# Write what changed under "Unreleased" in CHANGELOG.md first. That becomes the new version's section.
# Only version.txt and CHANGELOG.md are committed.
param([string]$Version,[string]$Message)
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'release-lib.ps1')
$now=[version](Get-ReleaseVersion)
if(!$Version){$Version="$($now.Major).$($now.Minor).$($now.Build+1)"}
if($Version -notmatch '^\d+\.\d+\.\d+$' -or [version]$Version -le $now){throw "The new version has to look like 0.8.1 and be higher than $now."}
Push-Location $Repo
try{
 $branch="$(git rev-parse --abbrev-ref HEAD)".Trim()
 if($branch -eq 'HEAD'){throw "No branch is checked out."}
 if(git diff --cached --name-only){throw 'Something is already staged. Commit or unstage it first.'}
 if(git status --porcelain -- version.txt){throw 'version.txt already has uncommitted changes.'}
 git fetch --quiet origin $branch;if($LASTEXITCODE){throw 'GitHub could not be reached.'}
 if([int](git rev-list --count "HEAD..origin/$branch")){throw "origin/$branch has newer commits. Pull first."}
 $log=Join-Path $Repo 'CHANGELOG.md'
 $text=Step-Changelog ([IO.File]::ReadAllText($log)) $Version
 Write-Text $log $text;Write-Text (Join-Path $Repo 'version.txt') "$Version`n"
 $subject="DualNet $Version";if($Message){$subject+=": $Message"}
 # Same author as the last commit, so that a private default address doesn't get published.
 git -c "user.name=$(git log -1 --format=%an)" -c "user.email=$(git log -1 --format=%ae)" commit --quiet -m $subject -- version.txt CHANGELOG.md
 if($LASTEXITCODE){throw 'The commit failed. version.txt and CHANGELOG.md are written but not committed.'}
 git push --quiet origin $branch;if($LASTEXITCODE){throw 'The push failed. The version is committed but not pushed.'}
 Write-Host "$subject is committed and pushed. Next: scripts\release.ps1"
}finally{Pop-Location}

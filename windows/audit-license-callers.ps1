# SPDX-License-Identifier: GPL-3.0-only
[CmdletBinding()]
param([switch]$RequireNoShawn)
$ErrorActionPreference = 'Stop'
if ($env:GITHUB_ACTIONS -ne 'true' -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'This inventory is restricted to GitHub-hosted CI.'
}
function Get-CallerHits([string]$Text) {
    # Consumer-side lexical inventory; no assembly metadata, build output or vendor contents.
    foreach ($entry in @(
        @{ Kind = 'namespace_or_assembly'; Pattern = '(?i)\bShawn\.Utils(?:\.[A-Za-z0-9_]+)*\b' }
        @{ Kind = 'logging_member'; Pattern = '\bSimpleLogHelper\s*\.\s*[A-Za-z_][A-Za-z0-9_]*' }
        @{ Kind = 'update_member'; Pattern = '\bVersionHelper(?:\s*\.\s*[A-Za-z_][A-Za-z0-9_]*)?' }
        @{ Kind = 'language_interface'; Pattern = '\bILanguageService\b' }
    )) {
        foreach ($token in [regex]::Matches($Text, $entry.Pattern)) {
            [pscustomobject]@{ Kind = $entry.Kind; Token = ($token.Value -replace '\s+','') }
        }
    }
}
$sample = @(Get-CallerHits 'using Shawn.Utils.Wpf; SimpleLogHelper.Error(e); VersionHelper.CheckUpdateResult; ILanguageService;')
if ($sample.Count -ne 4 -or @(Get-CallerHits 'LocalRelayCommand RdpSync.Platform.LocalObservableObject').Count -ne 0) {
    throw 'Inventory self-check failed.'
}
$root = [IO.Path]::GetFullPath($env:GITHUB_WORKSPACE)
Push-Location -LiteralPath $root
try {
    $paths = @(git -c core.quotePath=false ls-files -- windows/Ui windows/RdpSync.Tests windows/RdpSync.sln .gitmodules)
    if ($LASTEXITCODE -ne 0 -or $paths.Count -lt 2) { throw 'Could not enumerate tracked consumers.' }
    $files = @(foreach ($path in $paths) {
        if ($path -ne '.gitmodules' -and $path -notmatch '^windows/(?:Ui/|RdpSync\.Tests/|RdpSync\.sln$)') { continue }
        if ($path -ne '.gitmodules' -and $path -notmatch '\.(?:cs|xaml|csproj|sln|props|targets)$') { continue }
        if ($path -match '(?:^|/)(?:Shawn\.Utils|obj|bin)(?:/|$)|["\x00-\x1f]') { continue }
        $file = Get-Item -LiteralPath $path
        if ($file.PSIsContainer -or ($file.Attributes -band [IO.FileAttributes]::ReparsePoint)) { continue }
        if ($file.Length -gt 10000000) { throw "Unexpectedly large tracked source: $path" }
        $hits = @(Get-CallerHits ([IO.File]::ReadAllText($file.FullName)))
        if ($hits.Count -gt 0) {
            [ordered]@{
                path = $path
                matches = @($hits | Group-Object Kind,Token | ForEach-Object {
                    [ordered]@{ kind = $_.Group[0].Kind; token = $_.Group[0].Token; count = $_.Count }
                })
            }
        }
    })
    $known = @($files | Where-Object { @($_.matches | Where-Object kind -eq 'namespace_or_assembly').Count -gt 0 })
    $head = (git rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0 -or $head -notmatch '^[0-9a-f]{40}$') { throw 'Missing checkout identity.' }
    $result = [ordered]@{
        schema = 1
        scope = 'Tracked RdpSync consumer sources only; lexical matches are not binary or license clearance'
        checkout = $head
        pull_head = $env:RDPSYNC_PR_HEAD
        files_with_shawn_namespace_or_assembly = $known.Count
        files = $files
    }
    $out = Join-Path $env:RUNNER_TEMP 'rdpsync-windows-license-callers.json'
    $result | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $out -Encoding utf8
    Write-Host "Tracked consumer files with Shawn namespace or assembly tokens: $($known.Count)"
    if ($RequireNoShawn -and $known.Count -gt 0) {
        throw 'Tracked Shawn references remain. No Windows binary redistribution clearance.'
    }
} finally {
    Pop-Location
}

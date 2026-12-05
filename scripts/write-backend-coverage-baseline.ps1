#Requires -Version 7.0
param(
    [Parameter(Mandatory)][string]$Report,
    [Parameter(Mandatory)][string]$Output,
    [switch]$Verify,
    [string]$CoverageSettings = 'backend-contracts/core-api-coverage.runsettings',
    [string]$SourceRoot,
    [string]$Scope = 'Passi core: three deployed hosts and eight first-party dependency assemblies; not whole-repository coverage',
    [string[]]$ExcludedFirstPartyBackends = @('mailler/backend-dotnet/Mailler.Api: separate service, unmeasured', 'SampleApi: sample host, unmeasured')
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$root = Split-Path -Parent $PSScriptRoot
$coverageSourceRoot = if ($SourceRoot) { Join-Path $root $SourceRoot } else { $root }
$settings = Join-Path $root $CoverageSettings
[xml]$configuration = Get-Content -LiteralPath $settings
$include = $configuration.RunSettings.DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Include
$expected = @([regex]::Matches($include, '\[([^\]]+)\]') | ForEach-Object { $_.Groups[1].Value } | Sort-Object)
[xml]$coverage = Get-Content -LiteralPath $Report
$packages = @($coverage.coverage.packages.package)
$actual = @($packages | ForEach-Object { [string]$_.name } | Sort-Object)
if (@(Compare-Object $expected $actual).Count -ne 0) {
    throw "Coverage assembly scope differs. Expected: $($expected -join ', '); actual: $($actual -join ', ')"
}
if (!$Verify -and (Test-Path -LiteralPath $Output)) { throw 'Baseline already exists; preserve it and create an explicitly versioned successor.' }
$assemblyLines = @()
$files = [ordered]@{}
foreach ($package in $packages) {
    $lines = [Collections.Generic.HashSet[string]]::new()
    foreach ($class in $package.classes.class) {
        $relative = ([string]$class.filename).Replace('\', '/')
        $source = Join-Path $coverageSourceRoot $relative
        if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw "Coverage source missing: $relative" }
        $relative = [IO.Path]::GetRelativePath($root, $source).Replace('\', '/')
        $files[$relative] = (Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash.ToLowerInvariant()
        foreach ($line in $class.SelectNodes('lines/line')) { $null = $lines.Add("$relative|$($line.number)") }
    }
    $assemblyLines += [ordered]@{ assembly = [string]$package.name; uniqueSourceLines = $lines.Count }
}
$manifest = [ordered]@{
    schemaVersion = 1
    scope = $Scope
    settingsSha256 = (Get-FileHash -LiteralPath $settings -Algorithm SHA256).Hash.ToLowerInvariant()
    settings = $CoverageSettings
    excludedSourcePatterns = @($configuration.SelectNodes('//ExcludeByFile') | ForEach-Object { $_.InnerText })
    reportSha256 = (Get-FileHash -LiteralPath $Report -Algorithm SHA256).Hash.ToLowerInvariant()
    report = [IO.Path]::GetFullPath($Report)
    linesValid = [int]$coverage.coverage.'lines-valid'
    branchesValid = [int]$coverage.coverage.'branches-valid'
    assemblies = $assemblyLines
    sourceSha256 = $files
    excludedFirstPartyBackends = $ExcludedFirstPartyBackends
    exclusions = @('Test assemblies', 'Rust', 'Client code', 'Third-party/framework assemblies', 'GeneratedCodeAttribute')
    comparisonRule = 'Compare only the same settings, assembly inventory and source hashes. Source changes require an explicit versioned rebaseline. Never silently expand this denominator.'
}
if ($Verify) {
    $baseline = Get-Content -LiteralPath $Output -Raw | ConvertFrom-Json -AsHashtable
    foreach ($field in @('settingsSha256', 'linesValid', 'branchesValid')) {
        if ($baseline[$field] -ne $manifest[$field]) { throw "Baseline changed: $field" }
    }
    if (@(Compare-Object @($baseline.sourceSha256.Keys | Sort-Object) @($files.Keys | Sort-Object)).Count -ne 0) {
        throw 'Baseline source inventory changed'
    }
    foreach ($source in $files.Keys) {
        if ($baseline.sourceSha256[$source] -ne $files[$source]) { throw "Baseline source changed: $source" }
    }
    Write-Output "Verified unchanged coverage baseline: $Output"
    return
}
$manifest | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $Output -Encoding utf8
Write-Output "Baseline saved: $Output"

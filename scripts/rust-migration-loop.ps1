<#
.SYNOPSIS
Runs the remaining Rust backend migration in bounded, reviewable iterations.

.DESCRIPTION
The loop selects the first pending code phase from
tasks/rust-migration-loop/phases.json, invokes `codex exec` for exactly that
phase, then runs the Rust verification gates. It stops on completion, a manual
deployment gate, a blocked phase, a protected-scope change, or repeated failure.

The loop never deploys, never commits, never resets the working tree, and never
uses PASSI_CONTRACT_* as production configuration.

.PARAMETER MaxIterations
Maximum Codex iterations for this invocation. Default: 8.

.PARAMETER IterationTimeoutMinutes
Maximum wall-clock time for one Codex iteration. Default: 45.

.PARAMETER Model
Optional Codex model override. Default: Codex configuration.

.PARAMETER DryRun
Print the selected phase and command without invoking Codex.

.PARAMETER Fresh
Reset phase statuses to pending and clear the saved loop state.

.EXAMPLE
pwsh -File scripts/rust-migration-loop.ps1 -DryRun

.EXAMPLE
pwsh -File scripts/rust-migration-loop.ps1 -MaxIterations 6
#>
[CmdletBinding()]
param(
    [ValidateRange(0, 100)]
    [int]$MaxIterations = 8,

    [ValidateRange(1, 240)]
    [int]$IterationTimeoutMinutes = 45,

    [string]$Model = '',

    [switch]$DryRun,

    [switch]$Fresh
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repository = Split-Path -Parent $PSScriptRoot
$loopDirectory = Join-Path $repository 'tasks/rust-migration-loop'
$logDirectory = Join-Path $loopDirectory 'logs'
$phasePath = Join-Path $loopDirectory 'phases.json'
$statePath = Join-Path $loopDirectory 'state.json'
$promptPath = Join-Path $PSScriptRoot 'rust-migration-loop.prompt.md'
$rustDirectory = Join-Path $repository 'backend-rust'

$protectedPaths = @(
    'android-native',
    'ios',
    'MauiApp1',
    'MauiApp2',
    'MauiCommonServices',
    'MauiTest',
    'MauiViewModels',
    'ChatViewModel',
    'PassiChat',
    'WebApp/vue-project',
    'docker-compose.yml',
    'configs/haproxy/haproxy.cfg',
    '.github/workflows'
)

function Write-JsonFile {
    param(
        [Parameter(Mandatory = $true)][string]$Path,
        [Parameter(Mandatory = $true)]$Value
    )
    $Value | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $Path -Encoding UTF8
}

function Get-DefaultPhases {
    @(
        [ordered]@{
            id = 'oidc-logout-production'
            title = 'OIDC logout production configuration'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'oidc-check-production'
            title = 'OIDC check/session production configuration'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'oidc-login-production'
            title = 'OIDC login production configuration'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'news-production-config'
            title = 'News production configuration'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'smarthome-production-config'
            title = 'SmartHome production configuration'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'mcp-production-config'
            title = 'MCP production configuration'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'mail-send-production'
            title = 'Mail send production transport'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'mail-inbound-smtp'
            title = 'Mail inbound SMTP listener'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'cookie-dataprotection-runtime'
            title = 'Cookie and Data Protection runtime refresh/rotation'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'database-concurrency'
            title = 'Database concurrency and pooling'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'structured-observability'
            title = 'Structured logging, metrics, and health checks'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'passiapi-auth-start-signup-production'
            title = 'PassiAPI Auth/Start push and signup production transports'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'oidc-login-static-ui'
            title = 'Rust-served OpenIDC Vue login page and assets'
            kind = 'code'
            status = 'pending'
            notes = ''
        },
        [ordered]@{
            id = 'staging-canary-real-login'
            title = 'Staging canary with real login/session traffic'
            kind = 'manual'
            status = 'manual'
            notes = 'Requires deployment credentials and human approval.'
        },
        [ordered]@{
            id = 'production-route-switch'
            title = 'Production HAProxy route switch with rollback'
            kind = 'manual'
            status = 'manual'
            notes = 'Requires production change approval and monitoring.'
        },
        [ordered]@{
            id = 'retire-dotnet-fallbacks'
            title = 'Retire .NET backend fallbacks'
            kind = 'manual'
            status = 'manual'
            notes = 'Only after all production routes and rollback evidence pass.'
        }
    )
}

function Get-PhaseList {
    if (-not (Test-Path -LiteralPath $phasePath)) {
        $phases = Get-DefaultPhases
        Write-JsonFile -Path $phasePath -Value $phases
        return $phases
    }

    $raw = Get-Content -LiteralPath $phasePath -Raw
    try {
        $parsed = $raw | ConvertFrom-Json
    } catch {
        throw "Invalid phases.json; refusing to continue: $($_.Exception.Message)"
    }
    if ($null -eq $parsed) {
        throw 'phases.json is empty; refusing to continue.'
    }
    return @($parsed)
}

function Save-PhaseList {
    param($Phases)
    Write-JsonFile -Path $phasePath -Value @($Phases)
}

function Get-NextCodePhase {
    param($Phases)
    return ($Phases | Where-Object { $_.kind -eq 'code' -and $_.status -ne 'done' } | Select-Object -First 1)
}

function Set-PhaseStatus {
    param(
        $Phases,
        [string]$Id,
        [string]$Status,
        [string]$Notes
    )
    $phase = @($Phases | Where-Object { $_.id -eq $Id })[0]
    if ($null -eq $phase) {
        throw "Unknown phase: $Id"
    }
    $phase.status = $Status
    $phase.notes = $Notes
    $updatedAt = (Get-Date).ToUniversalTime().ToString('o')
    if ($phase -is [System.Collections.IDictionary]) {
        $phase['updatedAt'] = $updatedAt
    } else {
        if (-not ($phase.PSObject.Properties.Name -contains 'updatedAt')) {
            $phase | Add-Member -NotePropertyName updatedAt -NotePropertyValue $null
        }
        $phase.updatedAt = $updatedAt
    }
    Save-PhaseList -Phases $Phases
}

function Invoke-Gate {
    param(
        [string]$Name,
        [string[]]$Command,
        [string]$LogPath
    )
    "== $Name ==" | Add-Content -LiteralPath $LogPath -Encoding UTF8
    $output = & $Command[0] @($Command[1..($Command.Count - 1)]) 2>&1
    $exitCode = $LASTEXITCODE
    $output | Add-Content -LiteralPath $LogPath -Encoding UTF8
    return [pscustomobject]@{
        Name = $Name
        ExitCode = $exitCode
        Tail = (@($output | Select-Object -Last 25) -join [Environment]::NewLine)
    }
}

function Get-ProtectedSnapshot {
    Push-Location $repository
    try {
        $paths = @($protectedPaths)
        $tracked = (& git diff --binary -- $paths 2>$null | Out-String)
        $untracked = (& git ls-files --others --exclude-standard -- $paths 2>$null | Out-String)
        $material = $tracked + "`n" + $untracked
        $sha = [System.Security.Cryptography.SHA256]::Create()
        try {
            $bytes = [Text.Encoding]::UTF8.GetBytes($material)
            return [Convert]::ToBase64String($sha.ComputeHash($bytes))
        } finally {
            $sha.Dispose()
        }
    } finally {
        Pop-Location
    }
}

function Get-StatusSnapshot {
    Push-Location $repository
    try {
        return (& git status --short --untracked-files=all 2>$null | Out-String)
    } finally {
        Pop-Location
    }
}

function Select-NextPhase {
    param($Phases)
    $next = Get-NextCodePhase -Phases $Phases
    if ($null -eq $next) {
        return $null
    }
    return $next
}

if (-not (Test-Path -LiteralPath $loopDirectory)) {
    New-Item -ItemType Directory -Path $loopDirectory -Force | Out-Null
}
if (-not (Test-Path -LiteralPath $logDirectory)) {
    New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
}
if (-not (Test-Path -LiteralPath $promptPath)) {
    throw "Missing prompt file: $promptPath"
}

$phases = Get-PhaseList
if ($Fresh) {
    foreach ($phase in $phases) {
        if ($phase.kind -eq 'code') {
            $phase.status = 'pending'
            $phase.notes = ''
            $phase.updatedAt = $null
        }
    }
    Save-PhaseList -Phases $phases
    if (Test-Path -LiteralPath $statePath) {
        Remove-Item -LiteralPath $statePath -Force
    }
}

$state = $null
if (Test-Path -LiteralPath $statePath) {
    try {
        $state = Get-Content -LiteralPath $statePath -Raw | ConvertFrom-Json
    } catch {
        Write-Warning "Ignoring unreadable state.json: $($_.Exception.Message)"
        $state = $null
    }
}
if ($null -eq $state) {
    $state = [pscustomobject]@{
        status = 'running'
        iteration = 0
        startedAt = (Get-Date).ToUniversalTime().ToString('o')
        updatedAt = (Get-Date).ToUniversalTime().ToString('o')
        currentPhase = $null
        lastCodexExit = $null
        lastGate = $null
        lastGateFailure = $null
        consecutiveFailures = 0
    }
}

$codex = Get-Command codex -ErrorAction SilentlyContinue
if ($null -eq $codex -and -not $DryRun) {
    throw 'codex CLI not found on PATH.'
}
$codexPath = if ($null -ne $codex) { $codex.Source } else { 'codex' }

$runStamp = Get-Date -Format 'yyyyMMdd-HHmmss'
$runLogDirectory = Join-Path $logDirectory $runStamp
New-Item -ItemType Directory -Path $runLogDirectory -Force | Out-Null
$runSummary = Join-Path $runLogDirectory 'summary.log'

"Rust migration loop started $(Get-Date -Format o)" | Add-Content -LiteralPath $runSummary -Encoding UTF8
"Repository: $repository" | Add-Content -LiteralPath $runSummary -Encoding UTF8
"Max iterations: $MaxIterations" | Add-Content -LiteralPath $runSummary -Encoding UTF8

$baselineProtected = Get-ProtectedSnapshot
"Protected-scope baseline: $baselineProtected" | Add-Content -LiteralPath $runSummary -Encoding UTF8

$completedThisRun = 0
$stopReason = $null
$exitCode = 0

try {
    for ($attempt = 1; $attempt -le $MaxIterations; $attempt++) {
        $phases = Get-PhaseList
        $phase = Select-NextPhase -Phases $phases

        if ($null -eq $phase) {
            $manual = @($phases | Where-Object { $_.kind -eq 'manual' -and $_.status -ne 'done' })
            $state.status = 'code-complete'
            $state.currentPhase = $null
            $state.updatedAt = (Get-Date).ToUniversalTime().ToString('o')
            Write-JsonFile -Path $statePath -Value $state
            $stopReason = 'code-complete'
            "CODE PHASES COMPLETE. Manual gates remaining: $(($manual | ForEach-Object { $_.id }) -join ', ')" |
                Add-Content -LiteralPath $runSummary -Encoding UTF8
            break
        }

        if ($phase.status -eq 'blocked') {
            $state.status = 'blocked'
            $state.currentPhase = $phase.id
            $state.updatedAt = (Get-Date).ToUniversalTime().ToString('o')
            Write-JsonFile -Path $statePath -Value $state
            $stopReason = "blocked:$($phase.id)"
            "PHASE BLOCKED: $($phase.id) - $($phase.notes)" | Add-Content -LiteralPath $runSummary -Encoding UTF8
            $exitCode = 2
            break
        }

        $iterationNumber = [int]$state.iteration + 1

        if ($DryRun) {
            "DRY RUN: phase $($phase.id) status $($phase.status)" | Write-Output
            "DRY RUN: selected $($phase.title)" | Write-Output
            "DRY RUN: no state, phase file, or Codex session was changed" | Write-Output
            $stopReason = 'dry-run'
            break
        }

        $state.iteration = $iterationNumber
        $state.status = 'running'
        $state.currentPhase = $phase.id
        $state.updatedAt = (Get-Date).ToUniversalTime().ToString('o')
        Write-JsonFile -Path $statePath -Value $state

        if ($phase.status -eq 'pending') {
            Set-PhaseStatus -Phases $phases -Id $phase.id -Status 'in_progress' -Notes $phase.notes
        }

        $iterationDirectory = Join-Path $runLogDirectory ('iteration-{0:d3}-{1}' -f $iterationNumber, $phase.id)
        New-Item -ItemType Directory -Path $iterationDirectory -Force | Out-Null
        $promptFile = Join-Path $iterationDirectory 'prompt.md'
        $stdoutFile = Join-Path $iterationDirectory 'codex.stdout.log'
        $stderrFile = Join-Path $iterationDirectory 'codex.stderr.log'
        $lastMessageFile = Join-Path $iterationDirectory 'codex.last-message.md'
        $phaseBackup = Join-Path $iterationDirectory 'phases.before.json'
        $statusBefore = Join-Path $iterationDirectory 'git-status.before.txt'
        $statusAfter = Join-Path $iterationDirectory 'git-status.after.txt'

        Copy-Item -LiteralPath $phasePath -Destination $phaseBackup -Force
        Get-StatusSnapshot | Set-Content -LiteralPath $statusBefore -Encoding UTF8

        $currentPhase = @($phases | Where-Object { $_.id -eq $phase.id })[0]
        $prompt = Get-Content -LiteralPath $promptPath -Raw
        $prompt += "`n`nCURRENT PHASE`n"
        $prompt += "id: $($currentPhase.id)`n"
        $prompt += "title: $($currentPhase.title)`n"
        $prompt += "kind: $($currentPhase.kind)`n"
        $prompt += "status: $($currentPhase.status)`n"
        $prompt += "notes: $($currentPhase.notes)`n"
        if ($state.lastGateFailure) {
            $prompt += "`nPREVIOUS GATE FAILURE`n"
            $prompt += "name: $($state.lastGateFailure.name)`n"
            $prompt += "tail:`n$($state.lastGateFailure.tail)`n"
            $prompt += "Fix this first if it is still relevant.`n"
        }
        $prompt += "`nThe verifier will run cargo fmt --check, cargo test --lib, cargo test --bins, and strict Clippy after your turn.`n"
        $prompt | Set-Content -LiteralPath $promptFile -Encoding UTF8

        "Iteration $iterationNumber phase $($phase.id)" | Add-Content -LiteralPath $runSummary -Encoding UTF8
        "Prompt: $promptFile" | Add-Content -LiteralPath $runSummary -Encoding UTF8

        if ($DryRun) {
            "DRY RUN: would invoke $codexPath exec --cd $repository --sandbox workspace-write --color never --ephemeral --output-last-message $lastMessageFile -" |
                Add-Content -LiteralPath $runSummary -Encoding UTF8
            "DRY RUN: phase $($phase.id) status $($phase.status)" | Write-Output
            $stopReason = 'dry-run'
            break
        }

        $arguments = @(
            'exec',
            '--cd', $repository,
            '--sandbox', 'workspace-write',
            '--color', 'never',
            '--ephemeral',
            '--output-last-message', $lastMessageFile
        )
        if ($Model) {
            $arguments += @('--model', $Model)
        }
        $arguments += '-'

        $codexProcess = Start-Process -FilePath $codexPath -ArgumentList $arguments `
            -RedirectStandardInput $promptFile `
            -RedirectStandardOutput $stdoutFile `
            -RedirectStandardError $stderrFile `
            -PassThru -WindowStyle Hidden

        $timeoutMilliseconds = $IterationTimeoutMinutes * 60 * 1000
        $finished = $codexProcess.WaitForExit($timeoutMilliseconds)
        $timedOut = -not $finished
        if ($timedOut) {
            & taskkill /PID $codexProcess.Id /T /F 2>$null | Out-Null
            try { $codexProcess.WaitForExit(10000) | Out-Null } catch { }
            $state.lastCodexExit = 'timeout'
            $state.consecutiveFailures = [int]$state.consecutiveFailures + 1
            "Codex iteration timed out after $IterationTimeoutMinutes minutes." | Add-Content -LiteralPath $runSummary -Encoding UTF8
        } else {
            $state.lastCodexExit = $codexProcess.ExitCode
        }

        Get-StatusSnapshot | Set-Content -LiteralPath $statusAfter -Encoding UTF8

        $protectedAfter = Get-ProtectedSnapshot
        if ($protectedAfter -ne $baselineProtected) {
            $state.status = 'protected-scope-change'
            $state.updatedAt = (Get-Date).ToUniversalTime().ToString('o')
            Write-JsonFile -Path $statePath -Value $state
            $stopReason = 'protected-scope-change'
            "PROTECTED SCOPE CHANGED. Stopping. Baseline=$baselineProtected After=$protectedAfter" |
                Add-Content -LiteralPath $runSummary -Encoding UTF8
            $exitCode = 3
            break
        }

        $phasesAfter = $null
        try {
            $rawAfter = Get-Content -LiteralPath $phasePath -Raw
            $phasesAfter = @($rawAfter | ConvertFrom-Json)
        } catch {
            Copy-Item -LiteralPath $phaseBackup -Destination $phasePath -Force
            $state.status = 'invalid-phases-json'
            $state.updatedAt = (Get-Date).ToUniversalTime().ToString('o')
            Write-JsonFile -Path $statePath -Value $state
            $stopReason = 'invalid-phases-json'
            "phases.json became invalid; restored the previous copy and stopped: $($_.Exception.Message)" |
                Add-Content -LiteralPath $runSummary -Encoding UTF8
            $exitCode = 4
            break
        }

        $phaseAfter = @($phasesAfter | Where-Object { $_.id -eq $phase.id })[0]
        if ($null -eq $phaseAfter) {
            Copy-Item -LiteralPath $phaseBackup -Destination $phasePath -Force
            $state.status = 'invalid-phases-json'
            $state.updatedAt = (Get-Date).ToUniversalTime().ToString('o')
            Write-JsonFile -Path $statePath -Value $state
            $stopReason = 'missing-phase-after'
            "The current phase disappeared from phases.json; restored the previous copy and stopped." |
                Add-Content -LiteralPath $runSummary -Encoding UTF8
            $exitCode = 4
            break
        }

        $gateResults = @()
        $gateFailure = $null
        if (-not $timedOut -and $codexProcess.ExitCode -eq 0) {
            Push-Location $rustDirectory
            try {
                $gateResults += Invoke-Gate -Name 'fmt' -Command @('cargo', 'fmt', '--check') -LogPath (Join-Path $iterationDirectory 'gate-fmt.log')
                $gateResults += Invoke-Gate -Name 'lib' -Command @('cargo', 'test', '--lib') -LogPath (Join-Path $iterationDirectory 'gate-lib.log')
                $gateResults += Invoke-Gate -Name 'bins' -Command @('cargo', 'test', '--bins') -LogPath (Join-Path $iterationDirectory 'gate-bins.log')
                $gateResults += Invoke-Gate -Name 'clippy' -Command @('cargo', 'clippy', '--all-targets', '--', '-D', 'warnings') -LogPath (Join-Path $iterationDirectory 'gate-clippy.log')
            } finally {
                Pop-Location
            }
            $failedGates = @($gateResults | Where-Object { $_.ExitCode -ne 0 })
            if ($failedGates.Count -gt 0) {
                $gateFailure = $failedGates[0]
                $state.lastGate = $gateFailure.Name
                $state.lastGateFailure = [pscustomobject]@{
                    name = $gateFailure.Name
                    tail = $gateFailure.Tail
                }
                $state.consecutiveFailures = [int]$state.consecutiveFailures + 1
                if ($phaseAfter.status -eq 'done') {
                    Set-PhaseStatus -Phases $phasesAfter -Id $phaseAfter.id -Status 'in_progress' `
                        -Notes ($phaseAfter.notes + " Verifier gate '$($gateFailure.Name)' failed; completion reverted.")
                }
                "Gate failed: $($gateFailure.Name)" | Add-Content -LiteralPath $runSummary -Encoding UTF8
            } else {
                $state.lastGate = 'pass'
                $state.lastGateFailure = $null
                $state.consecutiveFailures = 0
                "All gates passed." | Add-Content -LiteralPath $runSummary -Encoding UTF8
            }
        } elseif (-not $timedOut) {
            $state.consecutiveFailures = [int]$state.consecutiveFailures + 1
            "Codex exited with $($codexProcess.ExitCode)." | Add-Content -LiteralPath $runSummary -Encoding UTF8
        }

        $phasesAfter = @(Get-Content -LiteralPath $phasePath -Raw | ConvertFrom-Json)
        $phaseAfter = @($phasesAfter | Where-Object { $_.id -eq $phase.id })[0]

        if ($phaseAfter.status -eq 'blocked') {
            $state.status = 'blocked'
            $state.currentPhase = $phaseAfter.id
            $state.updatedAt = (Get-Date).ToUniversalTime().ToString('o')
            Write-JsonFile -Path $statePath -Value $state
            $stopReason = "blocked:$($phaseAfter.id)"
            "PHASE BLOCKED: $($phaseAfter.id) - $($phaseAfter.notes)" | Add-Content -LiteralPath $runSummary -Encoding UTF8
            $exitCode = 2
            break
        }

        if ($phaseAfter.status -eq 'done' -and $null -eq $gateFailure) {
            $completedThisRun++
            "Phase complete: $($phaseAfter.id)" | Add-Content -LiteralPath $runSummary -Encoding UTF8
        }

        if ([int]$state.consecutiveFailures -ge 3) {
            $state.status = 'repeated-failure'
            $state.updatedAt = (Get-Date).ToUniversalTime().ToString('o')
            Write-JsonFile -Path $statePath -Value $state
            $stopReason = 'repeated-failure'
            "Stopping after 3 consecutive failures." | Add-Content -LiteralPath $runSummary -Encoding UTF8
            $exitCode = 5
            break
        }

        $state.currentPhase = $phaseAfter.id
        $state.updatedAt = (Get-Date).ToUniversalTime().ToString('o')
        Write-JsonFile -Path $statePath -Value $state
    }

    if ($null -eq $stopReason) {
        $state.status = 'max-iterations'
        $state.updatedAt = (Get-Date).ToUniversalTime().ToString('o')
        Write-JsonFile -Path $statePath -Value $state
        $stopReason = 'max-iterations'
    }
} finally {
    $baselineProtectedFinal = Get-ProtectedSnapshot
    if ($baselineProtectedFinal -ne $baselineProtected) {
        "WARNING: protected scope differs at exit." | Add-Content -LiteralPath $runSummary -Encoding UTF8
    }
    "Stopped: $stopReason" | Add-Content -LiteralPath $runSummary -Encoding UTF8
    "Completed phases this run: $completedThisRun" | Add-Content -LiteralPath $runSummary -Encoding UTF8
    "Logs: $runLogDirectory" | Add-Content -LiteralPath $runSummary -Encoding UTF8
}

"Loop result: $stopReason" | Write-Output
"Completed phases this run: $completedThisRun" | Write-Output
"Logs: $runLogDirectory" | Write-Output
exit $exitCode

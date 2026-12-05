<#
.SYNOPSIS
    Benchmark: runs the solver on a level collection, one level after the other, with a time limit per level.

.DESCRIPTION
    The standard benchmark of Sokoban solvers is the 90 original (XSokoban) levels with 10 minutes per level
    (https://sokoban-solver-statistics.sourceforge.io/statistics/XSokoban/Charts.html). That's the default here.

    One line per level is appended to the results file (tab-separated), so an interrupted run can be resumed with
    -Resume (the levels already in the file are skipped). At the end, a summary.

    Results: level, status (OK / WRONG / TIMEOUT / NO_SOLUTION / ERROR / CRASH), solve time (as the solver reports it,
    incl. goal room packing), wall time, pushes, moves, memory wipes, peak working set (MB).

.EXAMPLE
    .\tools\benchmark.ps1                                  # all 90 levels, 10 minutes each (up to 15 hours)
    .\tools\benchmark.ps1 -TimeoutSec 60                   # 1 minute each
    .\tools\benchmark.ps1 -From 1 -To 10                   # only original_1 .. original_10
    .\tools\benchmark.ps1 -Levels 1,2,3,4,9                # only these levels
    .\tools\benchmark.ps1 -Resume -Out benchmarks\original-20261205-2200.tsv   # continue an interrupted run
    $env:SOKO_MEM_GB = '8'; .\tools\benchmark.ps1          # solver switches are environment variables, as usual
    .\tools\benchmark.ps1 --deterministic                  # any other argument goes to the solver
#>
param(
    [string]$LevelDir = 'levels\original',
    [string]$Prefix = 'original_',
    [int]$From = 1,
    [int]$To = 90,
    [string[]]$Levels = @(),    # if set, only these level numbers (instead of -From .. -To); "1,2,3" also works
    [int]$TimeoutSec = 600,
    [string]$Out = '',
    [switch]$Resume,
    [switch]$NoBuild,
    [string]$LogDir = ''        # if set, the full output of every level is kept there
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
Set-Location $root
$exe = Join-Path $root 'bin\Release\net11.0\soko.exe'

if (-not $NoBuild) {
    Write-Host 'Building (Release)...'
    $build = & dotnet build soko.csproj -c Release 2>&1
    if ($LASTEXITCODE -ne 0) { $build | Select-Object -Last 20 | Write-Host; throw 'Build failed' }
}

if (-not $Out) {
    New-Item -ItemType Directory -Force (Join-Path $root 'benchmarks') | Out-Null
    $Out = Join-Path $root ("benchmarks\original-{0}.tsv" -f (Get-Date -Format 'yyyyMMdd-HHmm'))
}
$header = "level`tstatus`tsolve_s`twall_s`tpushes`tmoves`twipes`tpeak_mb"
$done = @{}
if ($Resume -and (Test-Path $Out)) {
    Get-Content $Out | Select-Object -Skip 1 | ForEach-Object { $done[($_ -split "`t")[0]] = $true }
    Write-Host "Resuming $Out ($($done.Count) levels done)"
} else {
    $header | Out-File $Out -Encoding utf8
}
if ($LogDir) { New-Item -ItemType Directory -Force $LogDir | Out-Null }

$commit = (& git rev-parse --short HEAD 2>$null)
$envs = (Get-ChildItem Env: | Where-Object { $_.Name -like 'SOKO_*' } | ForEach-Object { "$($_.Name)=$($_.Value)" }) -join ' '
# powershell -File passes "1,2,3" as one string: split it
$levelList = @(($Levels -join ',') -split '[,\s]+' | Where-Object { $_ } | ForEach-Object { [int]$_ })
$numbers = if ($levelList.Count -gt 0) { $levelList } else { $From..$To }
$which = if ($levelList.Count -gt 0) { "$Prefix$($levelList -join ',')" } else { "$Prefix$From..$To" }
# the arguments the script doesn't know go to the solver (e.g. --deterministic, --no-goal-room)
$solverArgs = @($args)
Write-Host "Levels $which, $TimeoutSec s each, commit $commit $envs $($solverArgs -join ' ')"
Write-Host "Results: $Out"
Write-Host ''

$tmp = Join-Path $env:TEMP 'soko-benchmark-output.txt'
foreach ($i in $numbers) {
    $name = "$Prefix$i"
    if ($done.ContainsKey($name)) { continue }
    $file = Join-Path $LevelDir "$name.sok"
    if (-not (Test-Path $file)) { Write-Host "$name - missing"; continue }

    # only one solver at a time: they would compete for the CPU and the memory
    Get-Process soko -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue

    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process -FilePath $exe -ArgumentList (@("`"$file`"") + $solverArgs) -NoNewWindow -PassThru -RedirectStandardOutput $tmp
    $peak = 0
    $timedOut = $false
    while (-not $p.WaitForExit(1000)) {
        try { $p.Refresh(); if ($p.WorkingSet64 -gt $peak) { $peak = $p.WorkingSet64 } } catch { }
        if ($sw.Elapsed.TotalSeconds -ge $TimeoutSec) { $timedOut = $true; $p.Kill(); $p.WaitForExit(); break }
    }
    $wall = $sw.Elapsed.TotalSeconds

    $raw = if (Test-Path $tmp) { Get-Content $tmp -Raw } else { '' }
    if ($null -eq $raw) { $raw = '' }
    if ($LogDir) { $raw | Out-File (Join-Path $LogDir "$name.txt") -Encoding utf8 }

    # the solve time: the solver's own "Time:" lines (goal room packing: the total)
    $solve = ''
    $gr = [regex]::Match($raw, 'Goal room packing: (\d+) pushes, (\d+) moves, total time (\S+)')
    $times = [regex]::Matches($raw, '(?m)^Time: (\S+)')
    if ($gr.Success) { $solve = [TimeSpan]::Parse($gr.Groups[3].Value).TotalSeconds }
    elseif ($times.Count -gt 0) { $solve = ($times | ForEach-Object { [TimeSpan]::Parse($_.Groups[1].Value).TotalSeconds } | Measure-Object -Sum).Sum }

    $pushes = ''; $moves = ''
    if ($gr.Success) { $pushes = $gr.Groups[1].Value; $moves = $gr.Groups[2].Value }
    else {
        $m = [regex]::Match($raw, '(?m)^(\d+) \(F/B:[^)]*\) pushes, (\d+) moves')
        if ($m.Success) { $pushes = $m.Groups[1].Value; $moves = $m.Groups[2].Value }
    }
    $wipes = [regex]::Matches($raw, 'Memory wipe #').Count

    $status =
        if ($timedOut) { 'TIMEOUT' }
        elseif ($raw -match '(?m)^OK') { 'OK' }
        elseif ($raw -match 'WRONG') { 'WRONG' }
        elseif ($raw -match 'No solution found') { 'NO_SOLUTION' }
        elseif ($raw -match 'ERROR') { 'ERROR' }
        else { 'CRASH' }
    if ($timedOut) { $solve = '' }

    $line = "{0}`t{1}`t{2}`t{3}`t{4}`t{5}`t{6}`t{7}" -f $name, $status,
        $(if ($solve -ne '') { [math]::Round($solve, 2) } else { '' }), [math]::Round($wall, 1), $pushes, $moves, $wipes, $(if ($peak -gt 0) { $peak -shr 20 } else { '' })
    $line | Out-File $Out -Append -Encoding utf8
    Write-Host ("{0,-13} {1,-11} {2,8} {3,6} pushes {4,3} wipes {5,6} MB" -f $name, $status,
        $(if ($solve -ne '') { '{0:F1}s' -f $solve } else { '-' }), $pushes, $wipes,
        $(if ($peak -gt 0) { $peak -shr 20 } else { '-' }))     # sampled every second: '-' for a level solved within a second
}

# summary (of everything in the results file, also after -Resume)
$rows = Get-Content $Out | Select-Object -Skip 1 | ForEach-Object {
    $c = $_ -split "`t"
    [pscustomobject]@{ level = $c[0]; status = $c[1]; solve = $(if ($c[2]) { [double]$c[2] } else { $null }) }
}
$ok = @($rows | Where-Object { $_.status -eq 'OK' })
Write-Host ''
Write-Host ("Solved {0} of {1} ({2} s limit)" -f $ok.Count, $rows.Count, $TimeoutSec)
foreach ($limit in 1, 10, 60, 600) {
    if ($limit -le $TimeoutSec) {
        Write-Host ("  within {0,4} s: {1}" -f $limit, @($ok | Where-Object { $_.solve -le $limit }).Count)
    }
}
if ($ok.Count -gt 0) { Write-Host ("  total solve time of the solved levels: {0:F0} s" -f ($ok | Measure-Object solve -Sum).Sum) }
$rows | Where-Object { $_.status -ne 'OK' } | Group-Object status | ForEach-Object {
    Write-Host ("  {0}: {1}" -f $_.Name, (($_.Group | ForEach-Object { $_.level -replace $Prefix, '' }) -join ', '))
}
Write-Host "Results: $Out"

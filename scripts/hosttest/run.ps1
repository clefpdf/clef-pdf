# Runs the tests in this folder and prints a summary; the full output is in results\. Exit code 1 when anything failed.
# usage: run.ps1 [-Names a,b] [-Jobs 3]     Works with Windows PowerShell 5.1 and later.
param([string[]] $Names = @(), [int] $Jobs = 3)
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$results = Join-Path $PSScriptRoot 'results'
if (Test-Path $results) { Remove-Item -Recurse -Force $results }
New-Item -ItemType Directory $results | Out-Null
$exe = if ($env:OS -eq 'Windows_NT') { '.exe' } else { '' }

$tests = @(Get-Content tests.txt | ForEach-Object {
    $name, $lines, $command = $_ -split '\|', 3
    $program, $arguments = $command -split ' ', 2
    [pscustomobject]@{ Name = $name; Lines = $lines -replace ',', '|'; Folder = Join-Path $PSScriptRoot 'native'; Program = $program; Arguments = $arguments }
})
$tests += @(Get-ChildItem suites -Directory | ForEach-Object {
    $xml = Join-Path $results "$($_.Name).xml"
    [pscustomobject]@{ Name = $_.Name; Lines = $null; Folder = $_.FullName; Program = $_.Name; Arguments = "--noheader --nocolor `"--result=$xml`"" }
})
# With -File, PowerShell passes a,b as one text.
$Names = @($Names -split ',')
if ($Names) { $tests = @($tests | Where-Object { $Names -contains $_.Name }) }
if (-not $tests) { Write-Output 'no such test'; exit 2 }

function Complete($test) {
    $seconds = [int]((Get-Date) - $test.Start).TotalSeconds
    $code = $test.Process.ExitCode
    $output = @(Get-Content (Join-Path $results "$($test.Name).log"))
    $state = 'FAILED'
    if ($null -eq $test.Lines) {
        $counts = "$($output | Where-Object { $_ -match '^\s*Test Count: ' } | Select-Object -First 1)".Trim() -replace '^Test Count: ', ''
        if ($code -eq 0 -and $counts -match '^[1-9]') { $state = 'passed'; $details = $counts }
        else { $details = "exit code $code, $(if ($counts) { $counts } else { 'no test ran' })" }
    }
    elseif ($code -ne 0) {
        $details = "exit code ${code}: $($output | Select-Object -Last 1) $(Get-Content (Join-Path $results "$($test.Name).err") | Select-Object -Last 1)"
    }
    else {
        $actual = @($output | Where-Object { $_ -cmatch $test.Lines })
        $expected = @(Get-Content "expected/$($test.Name).txt")
        if (($actual -join "`n") -ceq ($expected -join "`n")) { $state = 'passed'; $details = "exit code 0, $($expected.Count) lines are the same" }
        else { $details = "not the results of the computer that made this bundle: compare results/$($test.Name).log with expected/$($test.Name).txt" }
    }
    $text = '{0,-24} {1,-7} {2,5} s  {3}' -f $test.Name, $state, $seconds, $details
    Write-Host $text
    [pscustomobject]@{ Text = $text; Passed = $state -eq 'passed' }
}

$waiting = New-Object System.Collections.Queue (, $tests)
$running = @()
$done = @()
while ($waiting.Count -or $running) {
    while ($waiting.Count -and $running.Count -lt $Jobs) {
        $test = $waiting.Dequeue()
        $process = Start-Process -FilePath (Join-Path $test.Folder ($test.Program + $exe)) -ArgumentList $test.Arguments -WorkingDirectory $test.Folder -NoNewWindow -PassThru `
            -RedirectStandardOutput (Join-Path $results "$($test.Name).log") -RedirectStandardError (Join-Path $results "$($test.Name).err")
        $null = $process.Handle  # without this, ExitCode stays empty
        $test | Add-Member Process $process
        $test | Add-Member Start (Get-Date)
        $running += $test
    }
    Start-Sleep -Milliseconds 200
    $finished = @($running | Where-Object { $_.Process.HasExited })
    foreach ($test in $finished) { $test.Process.WaitForExit(); $done += Complete $test }
    $running = @($running | Where-Object { $finished -notcontains $_ })
}

$passed = @($done | Where-Object { $_.Passed }).Count
$summary = @('', "== $([Environment]::OSVersion.VersionString)") + @($done | ForEach-Object { $_.Text } | Sort-Object) + "$passed of $($tests.Count) passed"
$summary | Set-Content (Join-Path $results 'summary.txt')
Write-Output $summary
exit [int]($passed -ne $tests.Count)

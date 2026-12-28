param(
    [switch]$ReleaseReady,
    [switch]$IncludeV1,
    [switch]$IncludeUiSelfTest
)

# Pure ASCII, no BOM, Windows PowerShell 5.1 compatible Fail-Closed delivery gate.
Set-StrictMode -Version Latest
$ErrorActionPreference = "Continue"

try {
    [Console]::OutputEncoding = New-Object System.Text.UTF8Encoding($false)
    [Console]::InputEncoding = New-Object System.Text.UTF8Encoding($false)
} catch {
}
$OutputEncoding = New-Object System.Text.UTF8Encoding($false)

$RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..")).Path
$StageResults = New-Object System.Collections.Generic.List[string]
$FailedStages = New-Object System.Collections.Generic.List[string]

function Record-Stage {
    param([string]$Name, [bool]$Passed, [string]$Detail)
    $tag = if ($Passed) { "PASS" } else { "FAIL" }
    $line = "[$tag] $Name - $Detail"
    $StageResults.Add($line) | Out-Null
    Write-Host $line
    if (-not $Passed) {
        $FailedStages.Add($Name) | Out-Null
    }
}

function Resolve-PythonExe {
    $venvPy = Join-Path $RepoRoot ".build-venv\Scripts\python.exe"
    if (Test-Path $venvPy) {
        return $venvPy
    }
    $cmd = Get-Command python -ErrorAction SilentlyContinue
    if ($null -ne $cmd) {
        return $cmd.Source
    }
    return $null
}

function Resolve-DotnetExe {
    $localDotnet = Join-Path $env:LOCALAPPDATA "Microsoft\dotnet\dotnet.exe"
    if (Test-Path $localDotnet) {
        $env:DOTNET_ROOT = Split-Path $localDotnet -Parent
        $env:PATH = "$($env:DOTNET_ROOT);$($env:PATH)"
        return $localDotnet
    }
    $cmd = Get-Command dotnet -ErrorAction SilentlyContinue
    if ($null -ne $cmd) {
        return $cmd.Source
    }
    return $null
}

$PythonExe = Resolve-PythonExe
$DotnetExe = Resolve-DotnetExe
$env:DOTNET_CLI_UI_LANGUAGE = "en"
$env:VSLANG = "1033"

if ([string]::IsNullOrWhiteSpace($PythonExe)) {
    Record-Stage "Toolchain:Python" $false "python.exe not found"
    exit 1
}
if ([string]::IsNullOrWhiteSpace($DotnetExe)) {
    Record-Stage "Toolchain:Dotnet" $false "dotnet.exe not found"
    exit 1
}

$sdkOut = (& $DotnetExe --list-sdks 2>&1 | Out-String)
if ($LASTEXITCODE -ne 0 -or $sdkOut -notmatch "\d+\.\d+\.\d+") {
    Record-Stage "Toolchain:DotnetSDK" $false "No usable .NET SDK found at $DotnetExe"
    exit 1
}

Push-Location $RepoRoot
try {
    # Stage 1: Deterministic Redlines
    $redlineScript = Join-Path $RepoRoot "tools\check_redlines.py"
    if (-not (Test-Path $redlineScript)) {
        Record-Stage "1.Redlines" $false "Missing tools/check_redlines.py"
    } else {
        $rArgs = @("-X", "utf8", $redlineScript)
        if ($ReleaseReady) { $rArgs += "--release-ready" }
        $rOut = (& $PythonExe @rArgs 2>&1 | Out-String)
        $rExit = $LASTEXITCODE
        Write-Host $rOut.TrimEnd()
        if ($ReleaseReady) {
            $rOk = ($rExit -eq 0) -and ($rOut -notmatch "\[FAIL\]") -and ($rOut -notmatch "\[WARN\]") -and ($rOut -match "Redlines \(release-ready\): 0 FAIL, 0 WARN")
        } else {
            $rOk = ($rExit -eq 0) -and ($rOut -notmatch "\[FAIL\]") -and ($rOut -match "Redlines \(default\): 0 FAIL")
        }
        Record-Stage "1.Redlines" $rOk "exit=$rExit"
    }

    # Stage 2: v2 Core Unit Tests (anti-fake-green via TRX XML counters)
    $v2TestProj = Join-Path $RepoRoot "v2\tests\Guixu.Core.Tests\Guixu.Core.Tests.csproj"
    $v2TestFiles = @(Get-ChildItem (Join-Path $RepoRoot "v2\tests\Guixu.Core.Tests") -Filter "*Tests.cs" -ErrorAction SilentlyContinue)
    if (-not (Test-Path $v2TestProj) -or $v2TestFiles.Count -eq 0) {
        Record-Stage "2.v2-Core-Tests" $false "Missing Guixu.Core.Tests project or test files"
    } else {
        $trxDir = Join-Path $env:TEMP ("guixu-verify-trx-" + [guid]::NewGuid().ToString("N").Substring(0, 8))
        New-Item -ItemType Directory -Path $trxDir -Force | Out-Null
        try {
            $tArgs = @("test", $v2TestProj, "--nologo", "--verbosity", "minimal", "--results-directory", $trxDir, "--logger", "trx;LogFileName=results.trx")
            $tOut = (& $DotnetExe @tArgs 2>&1 | Out-String)
            $tExit = $LASTEXITCODE
            $trxFile = Join-Path $trxDir "results.trx"
            if ($tExit -ne 0 -or -not (Test-Path $trxFile)) {
                Write-Host $tOut.TrimEnd()
                Record-Stage "2.v2-Core-Tests" $false "exit=$tExit trxExists=$(Test-Path $trxFile)"
            } else {
                try {
                    [xml]$trx = Get-Content -Path $trxFile -Encoding UTF8
                    $summary = $trx.TestRun.ResultSummary
                    $outcome = [string]$summary.outcome
                    $counters = $summary.Counters
                    $total = [int]$counters.total
                    $passed = [int]$counters.passed
                    $failed = [int]$counters.failed
                    $errCnt = [int]$counters.error
                    $aborted = [int]$counters.aborted
                    $timeout = [int]$counters.timeout
                    $tOk = ($tExit -eq 0) -and ($outcome -ne "Failed") -and ($total -gt 0) -and ($passed -eq $total) -and ($failed -eq 0) -and ($errCnt -eq 0) -and ($aborted -eq 0) -and ($timeout -eq 0)
                    if (-not $tOk) {
                        Write-Host $tOut.TrimEnd()
                    }
                    Record-Stage "2.v2-Core-Tests" $tOk "passed=$passed/$total failed=$failed outcome=$outcome exit=$tExit"
                } catch {
                    Write-Host $tOut.TrimEnd()
                    Record-Stage "2.v2-Core-Tests" $false "TRX parse error: $($_.Exception.Message)"
                }
            }
        } finally {
            if (Test-Path $trxDir) {
                Remove-Item -Path $trxDir -Recurse -Force -ErrorAction SilentlyContinue
            }
        }
    }

    # Stage 3: v2 Full Solution Build
    $v2Sln = Join-Path $RepoRoot "v2\Guixu.slnx"
    if (-not (Test-Path $v2Sln)) {
        Record-Stage "3.v2-Sln-Build" $false "Missing v2/Guixu.slnx"
    } else {
        $bArgs = @("build", $v2Sln, "--nologo", "--verbosity", "minimal")
        $bOut = (& $DotnetExe @bArgs 2>&1 | Out-String)
        $bExit = $LASTEXITCODE
        $hasBuildErr = ($bOut -match ":\s*error\s+[A-Z]+\d+") -or ($bOut -match "Build FAILED") -or ($bOut -match "\u751f\u6210\u5931\u8d25")
        $bOk = ($bExit -eq 0) -and (-not $hasBuildErr)
        if (-not $bOk) {
            Write-Host $bOut.TrimEnd()
        }
        Record-Stage "3.v2-Sln-Build" $bOk "exit=$bExit"
    }

    # Optional Stage 4: legacy v1 Python Syntax & Unit Tests (v1 frozen; opt-in via -IncludeV1)
    if ($IncludeV1) {
        $pyFiles = @(Get-ChildItem $RepoRoot -Filter "*.py" -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -notlike ".*" })
        $pyTestFiles = @(Get-ChildItem $RepoRoot -Filter "test_*.py" -File -ErrorAction SilentlyContinue)
        if ($pyFiles.Count -eq 0 -or $pyTestFiles.Count -eq 0) {
            Record-Stage "4.v1-Python-Tests" $false "No root Python source or test_*.py files found"
        } else {
            $compilePaths = @($pyFiles | ForEach-Object { $_.FullName })
            $cOut = (& $PythonExe -X utf8 -m py_compile @compilePaths 2>&1 | Out-String)
            $cExit = $LASTEXITCODE
            if ($cExit -ne 0) {
                Write-Host $cOut.TrimEnd()
                Record-Stage "4.v1-Python-Tests" $false "py_compile failed (exit=$cExit)"
            } else {
                $uOut = (& $PythonExe -X utf8 -m unittest discover -s $RepoRoot -p "test_*.py" -v 2>&1 | Out-String)
                $uExit = $LASTEXITCODE
                $ranMatch = [regex]::Match($uOut, "Ran (\d+) tests?")
                $ranCount = if ($ranMatch.Success) { [int]$ranMatch.Groups[1].Value } else { 0 }
                $hasOkTail = $uOut -match "(?m)^OK(\s*\(.*\))?\s*$"
                $hasFailMark = $uOut -match "(?m)^(FAILED \(|ERROR:|FAIL:)"
                $uOk = ($uExit -eq 0) -and ($ranCount -gt 0) -and $hasOkTail -and (-not $hasFailMark)
                if (-not $uOk) {
                    Write-Host $uOut.TrimEnd()
                }
                Record-Stage "4.v1-Python-Tests" $uOk "py_compile=$($pyFiles.Count) unittest=$ranCount exit=$uExit"
            }
        }
    }

    # Optional Stage 5: v2 UI SelfTest
    if ($IncludeUiSelfTest) {
        $uiScript = Join-Path $RepoRoot "v2\tests\ui\selftest.py"
        $agentExe = Join-Path $RepoRoot "v2\artifacts\agent\Guixu.Agent.exe"
        $appExe = Join-Path $RepoRoot "v2\src\Guixu.App\bin\Release\net10.0-windows10.0.19041.0\win-x64\Guixu.App.exe"
        if (-not (Test-Path $uiScript) -or -not (Test-Path $agentExe) -or -not (Test-Path $appExe)) {
            Record-Stage "5.v2-UI-SelfTest" $false "Missing selftest.py or Release binaries (publish Agent + Release build App first)"
        } else {
            $uiOut = (& $PythonExe -X utf8 $uiScript light 2>&1 | Out-String)
            $uiExit = $LASTEXITCODE
            Write-Host $uiOut.TrimEnd()
            $uiOk = ($uiExit -eq 0) -and ($uiOut -match "\u901a\u8fc7\s+[1-9]\d*\uff0c\u5931\u8d25\s+0(?!\d)")
            Record-Stage "5.v2-UI-SelfTest" $uiOk "exit=$uiExit"
        }
    }
} finally {
    Pop-Location
}

Write-Host "---- verify_all summary ----"
if ($FailedStages.Count -eq 0) {
    Write-Host "VERIFY_ALL: PASS ($($StageResults.Count) stages)"
    exit 0
} else {
    Write-Host "VERIFY_ALL: FAIL (failed: $($FailedStages -join ', '))"
    exit 1
}

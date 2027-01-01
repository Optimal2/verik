# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

# Runs the opt-in regtest RPC category and writes a credential-free English JSON report.
param(
    [string]$ReportPath = 'artifacts/regtest/regtest-report.json',
    [switch]$Simulator
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new()
$OutputEncoding = [Text.UTF8Encoding]::new()
if (Test-Path Variable:PSNativeCommandUseErrorActionPreference)
{
    $PSNativeCommandUseErrorActionPreference = $false
}

$RepoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$ReportFullPath = if ([IO.Path]::IsPathRooted($ReportPath))
{
    [IO.Path]::GetFullPath($ReportPath)
}
else
{
    [IO.Path]::GetFullPath((Join-Path $RepoRoot $ReportPath))
}
$ReportDirectory = [IO.Path]::GetDirectoryName($ReportFullPath)
$ArtifactDirectory = Join-Path $ReportDirectory (([IO.Path]::GetFileNameWithoutExtension($ReportFullPath)) + '-proof')
New-Item -ItemType Directory -Force -Path $ReportDirectory | Out-Null

function Write-FallbackReport
{
    param(
        [Parameter(Mandatory)][string]$Step,
        [Parameter(Mandatory)][string]$Message
    )

    $document = [ordered]@{
        report_version = 1
        overall = 'FAIL'
        generated_at = [DateTimeOffset]::UtcNow.ToString('o', [Globalization.CultureInfo]::InvariantCulture)
        node_version = $null
        chain = $null
        genesis_hash = $null
        steps = @([ordered]@{
            name = $Step
            status = 'FAIL'
            rpc_calls = @()
            failed_rpc_call = $null
            detail = $Message
        })
        artifacts = [ordered]@{ proof = $null; trust_archive = $null; raw_header = $null }
    }
    $json = $document | ConvertTo-Json -Depth 8
    [IO.File]::WriteAllText($ReportFullPath, $json + "`n", [Text.UTF8Encoding]::new($false))
}

try
{
    if ($Simulator)
    {
        if ([string]::IsNullOrWhiteSpace($env:VERIK_REGTEST_RPC_URL))
        {
            $env:VERIK_REGTEST_RPC_URL = 'http://127.0.0.1:18443/'
        }
        $env:VERIK_REGTEST_RPC_USER = 'synthetic-simulator-user'
        $env:VERIK_REGTEST_RPC_PASSWORD = 'synthetic-simulator-password'
        $env:VERIK_REGTEST_SIMULATOR = '1'
    }
    else
    {
        if ([string]::IsNullOrWhiteSpace($env:VERIK_REGTEST_RPC_URL) -or
            [string]::IsNullOrWhiteSpace($env:VERIK_REGTEST_RPC_USER))
        {
            Write-FallbackReport 'configuration' 'Set VERIK_REGTEST_RPC_URL and VERIK_REGTEST_RPC_USER.'
            Write-Host "FAIL: configuration. Report: $ReportFullPath"
            exit 2
        }
        if ([string]::IsNullOrWhiteSpace($env:VERIK_REGTEST_EXPECTED_GENESIS_HASH))
        {
            Write-FallbackReport 'configuration' 'Pin the trusted hash in VERIK_REGTEST_EXPECTED_GENESIS_HASH.'
            Write-Host "FAIL: configuration. Report: $ReportFullPath"
            exit 2
        }
        $hasPassword = $null -ne $env:VERIK_REGTEST_RPC_PASSWORD
        $hasPasswordFile = -not [string]::IsNullOrWhiteSpace($env:VERIK_REGTEST_RPC_PASSWORD_FILE)
        if ($hasPassword -eq $hasPasswordFile)
        {
            Write-FallbackReport 'configuration' 'Set exactly one of VERIK_REGTEST_RPC_PASSWORD and VERIK_REGTEST_RPC_PASSWORD_FILE.'
            Write-Host "FAIL: configuration. Report: $ReportFullPath"
            exit 2
        }
    }

    $env:VERIK_REGTEST_REPORT_PATH = $ReportFullPath
    $env:VERIK_REGTEST_ARTIFACT_DIRECTORY = $ArtifactDirectory
    Push-Location $RepoRoot
    try
    {
        $arguments = @(
            'test', 'tests/Vdo.Register.ScooterCoin.Node.Tests/Vdo.Register.ScooterCoin.Node.Tests.csproj',
            '--configuration', 'Release', '--nologo',
            '--filter', 'KraverRegtestRpc=true',
            '--results-directory', $ReportDirectory,
            '--logger', 'trx'
        )
        $testOutput = @(& dotnet @arguments 2>&1)
        $testExit = $LASTEXITCODE
        $testOutput | ForEach-Object { Write-Host $_.ToString() }
    }
    finally
    {
        Pop-Location
    }

    if (-not (Test-Path -LiteralPath $ReportFullPath -PathType Leaf))
    {
        Write-FallbackReport 'test_execution' "The regtest test did not produce its report. dotnet test exit code: $testExit."
        Write-Host "FAIL: test_execution. Report: $ReportFullPath"
        exit 1
    }

    try
    {
        $report = Get-Content -Raw -LiteralPath $ReportFullPath | ConvertFrom-Json
    }
    catch
    {
        Write-FallbackReport 'report_validation' 'The test report is not valid JSON.'
        Write-Host "FAIL: report_validation. Report: $ReportFullPath"
        exit 1
    }

    foreach ($step in @($report.steps))
    {
        Write-Host ("{0}: {1} — {2}" -f $step.status, $step.name, $step.detail)
        if ($step.status -eq 'FAIL' -and -not [string]::IsNullOrWhiteSpace([string]$step.failed_rpc_call))
        {
            Write-Host "Failed RPC call: $($step.failed_rpc_call)"
        }
    }

    Write-Host "Node version: $($report.node_version)"
    Write-Host "Chain: $($report.chain)"
    Write-Host "Genesis hash: $($report.genesis_hash)"
    Write-Host "Report: $ReportFullPath"
    if ($testExit -ne 0 -or $report.overall -ne 'PASS')
    {
        Write-Host 'REGTEST CHECK FAILED'
        exit 1
    }

    Write-Host 'REGTEST CHECK PASSED'
    exit 0
}
catch
{
    Write-FallbackReport 'command_execution' $_.Exception.Message
    Write-Host "REGTEST CHECK FAILED: $($_.Exception.Message)"
    Write-Host "Report: $ReportFullPath"
    exit 1
}

# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

# Verik: samlad acceptans, restore, replay, avbrott, fork och offlinekontroll | pwsh scripts/test-local.ps1 -Configuration Release
# Calls the existing local CI gate, then maps every P11 row to its real acceptance test and TRX outcome.
# Only isolated loopback resources and synthetic data are used; no existing service is selected.
param(
    [ValidateSet('Release')]
    [string]$Configuration = 'Release'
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
$Scratch = $env:VERIK_TEST_SCRATCH
if ([string]::IsNullOrWhiteSpace($Scratch))
{
    $Scratch = [IO.Path]::GetTempPath()
}
$ResultsDirectory = Join-Path $Scratch ("vdo-p11-results-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $ResultsDirectory | Out-Null

Push-Location $RepoRoot
try
{
    Write-Host '== SAMLAD ACCEPTANS: befintlig lokal CI-grind med PostgreSQL och ScooterCoin-simulator =='
    & (Join-Path $PSScriptRoot 'local-ci.ps1') -Snabb -MedPostgres -MedScooterCoinSim
    if ($LASTEXITCODE -ne 0)
    {
        throw "Den befintliga CI-grinden avslutades med slutkod $LASTEXITCODE."
    }

    Write-Host ''
    Write-Host '== SAMLAD ACCEPTANS: P11-matrisen mot verkliga komponenter =='
    $testArguments = @(
        'test', 'tests/Vdo.Acceptance.Tests/Vdo.Acceptance.Tests.csproj',
        '--configuration', $Configuration,
        '--no-build',
        '--filter', 'FullyQualifiedName~Vdo.Acceptance.Tests.Samlad',
        '--results-directory', $ResultsDirectory,
        '--logger', 'trx',
        '--logger', 'console;verbosity=normal'
    )
    $testOutput = @(& dotnet @testArguments 2>&1)
    $testExit = $LASTEXITCODE
    $testOutput | ForEach-Object { Write-Host $_.ToString() }

    $manifestPath = Join-Path $RepoRoot 'test-vectors/acceptance/rows.json'
    $manifest = Get-Content -Raw -LiteralPath $manifestPath | ConvertFrom-Json
    if ([string]$manifest.format -ne 'vdo-p11-row-manifest-v1')
    {
        throw 'Acceptansradmanifestet har okänt format.'
    }

    $trxFiles = @(Get-ChildItem -LiteralPath $ResultsDirectory -Filter '*.trx' -File)
    if ($trxFiles.Count -ne 1)
    {
        throw "Förväntade exakt en P11-TRX men hittade $($trxFiles.Count)."
    }

    [xml]$trx = Get-Content -Raw -LiteralPath $trxFiles[0].FullName
    $summary = $trx.SelectSingleNode('//*[local-name()="ResultSummary"]')
    if ($null -eq $summary -or [string]$summary.outcome -ne 'Completed')
    {
        throw 'P11-TRX saknar Completed-sammanfattning; en avbruten testvärd godkänns inte.'
    }
    $unitResults = @($trx.SelectNodes('//*[local-name()="UnitTestResult"]'))
    $table = [Collections.Generic.List[object]]::new()
    $invalid = 0
    $passed = 0
    $skipped = 0

    foreach ($row in $manifest.rows)
    {
        $method = [string]$row.test
        $matches = @($unitResults | Where-Object {
            $testName = [string]$_.testName
            $testName -eq $method -or $testName.EndsWith('.' + $method, [StringComparison]::Ordinal)
        })
        if ($matches.Count -ne 1)
        {
            $table.Add([pscustomobject]@{ Row = [string]$row.row; Test = $method; Outcome = 'SAKNAS/MULTIPLA'; Reason = "TRX-träffar=$($matches.Count)" })
            $invalid++
            continue
        }

        $result = $matches[0]
        $outcome = [string]$result.outcome
        $reasonNode = $result.SelectSingleNode('./*[local-name()="Output"]/*[local-name()="ErrorInfo"]/*[local-name()="Message"]')
        $reason = if ($null -eq $reasonNode) { '' } else { [string]$reasonNode.InnerText }
        if ($outcome -eq 'Passed')
        {
            $passed++
            $display = 'GODKÄND'
        }
        elseif ($outcome -eq 'NotExecuted')
        {
            $skipped++
            $display = 'ÖVERHOPPAD'
            if (-not [bool]$row.allow_skip)
            {
                $invalid++
                $reason = ($reason + ' [Ej tillåten skip: binärer eller testhook måste åtgärdas.]').Trim()
            }
        }
        else
        {
            $invalid++
            $display = 'MISSLYCKAD'
            if ([string]::IsNullOrWhiteSpace($reason))
            {
                $reason = "TRX-outcome=$outcome"
            }
        }
        $table.Add([pscustomobject]@{ Row = [string]$row.row; Test = $method; Outcome = $display; Reason = $reason })
    }

    Write-Host ''
    Write-Host '== P11-SAMMANFATTNING: acceptansrad | test | utfall | orsak =='
    Write-Host 'RAD | TEST | UTFALL | ORSAK'
    foreach ($entry in $table)
    {
        Write-Host ("{0} | {1} | {2} | {3}" -f $entry.Row, $entry.Test, $entry.Outcome, $entry.Reason)
    }
    Write-Host ("P11-ANTAL: godkända={0}, överhoppade={1}, felaktiga/saknade/ej tillåtna skips={2}, manifestposter={3}" -f
        $passed, $skipped, $invalid, $table.Count)

    if ($testExit -ne 0)
    {
        Write-Host "P11-testkommandot avslutades med slutkod $testExit."
        $invalid++
    }
    if ($invalid -gt 0)
    {
        Write-Host 'SAMLAD ACCEPTANS MISSLYCKAD. Endast det dokumenterade live-nodsundantaget tillåts.'
        exit 1
    }

    Write-Host 'SAMLAD ACCEPTANS GODKÄND: samtliga icke-undantagna matrisrader körde och passerade.'
}
finally
{
    Pop-Location
}

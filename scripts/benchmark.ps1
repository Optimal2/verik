# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

param(
    [string]$ResultPath,
    [string]$PostgresConnectionString,
    [switch]$Smoke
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
if ([string]::IsNullOrWhiteSpace($ResultPath))
{
    $ResultPath = Join-Path $RepoRoot 'artifacts/benchmarks/performance.json'
}
elseif (-not [IO.Path]::IsPathRooted($ResultPath))
{
    $ResultPath = Join-Path $RepoRoot $ResultPath
}

Push-Location $RepoRoot
try
{
    # Child processes inherit this priority. The benchmark itself is sequential and its worker pool is capped at four.
    [Diagnostics.Process]::GetCurrentProcess().PriorityClass = [Diagnostics.ProcessPriorityClass]::BelowNormal
    $env:DOTNET_PROCESSOR_COUNT = '4'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    if ($PSBoundParameters.ContainsKey('PostgresConnectionString'))
    {
        $env:VDO_BENCHMARK_POSTGRES = $PostgresConnectionString
    }

    & dotnet build tests/Vdo.Benchmarks/Vdo.Benchmarks.csproj --configuration Release --nologo -m:1
    if ($LASTEXITCODE -ne 0)
    {
        throw "Benchmark build failed with exit code $LASTEXITCODE."
    }

    $assembly = Join-Path $RepoRoot 'tests/Vdo.Benchmarks/bin/Release/net10.0/Vdo.Benchmarks.dll'
    $arguments = @($assembly, '--repo-root', $RepoRoot, '--result', $ResultPath, '--max-threads', '4')
    if ($Smoke)
    {
        $arguments += '--smoke'
    }

    & dotnet @arguments
    if ($LASTEXITCODE -ne 0)
    {
        throw "Benchmark failed with exit code $LASTEXITCODE."
    }
    if (-not (Test-Path -LiteralPath $ResultPath -PathType Leaf))
    {
        throw "Benchmark did not create the requested result file: $ResultPath"
    }

    Write-Host "JSON result: $ResultPath"
}
finally
{
    Pop-Location
}

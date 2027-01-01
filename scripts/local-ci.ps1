# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

# Verik: lokal CI-grind (bygg, test, formatkontroll, vektorer) | pwsh scripts/local-ci.ps1
# Runs without elevation and never installs software or manages services.
# The repository root is resolved from this script, not from the caller's location.
param(
    [switch]$Snabb,
    [switch]$MedPostgres,
    [switch]$MedPostgresLast,
    [switch]$MedScooterCoinSim,
    [switch]$MedFabricSim,
    [switch]$MedAdversarialSweep,
    [switch]$MedDemoBundle,
    [switch]$MedPyVerify
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ($MedPostgresLast)
{
    $MedPostgres = $true
}
[Console]::OutputEncoding = [Text.UTF8Encoding]::new()
$OutputEncoding = [Text.UTF8Encoding]::new()
if (Test-Path Variable:PSNativeCommandUseErrorActionPreference)
{
    $PSNativeCommandUseErrorActionPreference = $false
}

$RepoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$script:StepNumber = 0
$script:StepResults = [Collections.Generic.List[object]]::new()
$script:AssemblyResults = [Collections.Generic.List[object]]::new()

function Invoke-Step
{
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][scriptblock]$Action
    )

    $script:StepNumber++
    $number = $script:StepNumber
    Write-Host ""
    Write-Host "== STEG ${number}: $Name =="
    $timer = [Diagnostics.Stopwatch]::StartNew()
    try
    {
        & $Action
    }
    catch
    {
        $timer.Stop()
        $elapsed = $timer.Elapsed.ToString('mm\:ss\.fff', [Globalization.CultureInfo]::InvariantCulture)
        $script:StepResults.Add([pscustomobject]@{ Step = $number; Name = $Name; Duration = $elapsed; Outcome = 'MISSLYCKAT' })
        Write-Host "STEG $number MISSLYCKAT ($elapsed): $($_.Exception.Message)"
        exit 1
    }

    $timer.Stop()
    $elapsed = $timer.Elapsed.ToString('mm\:ss\.fff', [Globalization.CultureInfo]::InvariantCulture)
    $script:StepResults.Add([pscustomobject]@{ Step = $number; Name = $Name; Duration = $elapsed; Outcome = 'OK' })
    Write-Host "STEG $number OK ($elapsed): $Name"
}

function Invoke-DotNet
{
    param([Parameter(Mandatory)][string[]]$Arguments)

    & dotnet @Arguments 2>&1 | ForEach-Object { Write-Host $_.ToString() }
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0)
    {
        throw "dotnet $($Arguments[0]) avslutades med slutkod $exitCode."
    }
}

function Invoke-IsolatedTestProject
{
    param(
        [Parameter(Mandatory)][string]$Name,
        [Parameter(Mandatory)][string]$Project,
        [Parameter(Mandatory)][string]$Filter,
        [Parameter(Mandatory)][string]$ResultsDirectory
    )

    Write-Host $Name
    $testArguments = @(
        'test', $Project,
        '--configuration', 'Release', '--no-build',
        '--filter', $Filter,
        '--results-directory', $ResultsDirectory,
        '--logger', 'trx'
    )
    $testOutput = @(& dotnet @testArguments 2>&1)
    $testExit = $LASTEXITCODE
    $testOutput | ForEach-Object { Write-Host $_.ToString() }
    $testText = ($testOutput | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
    if ($testText -match '(?i)(test host process crashed|testhost.*(aborted|crash)|active test run was aborted|test run.*aborted)')
    {
        throw 'En isolerad testvärd avbröts eller kraschade; resultatet godkänns aldrig tyst.'
    }

    if ($testExit -ne 0)
    {
        throw "Isolerad dotnet test avslutades med slutkod $testExit."
    }
}

function Get-TrackedFiles
{
    $files = @(& git ls-files)
    if ($LASTEXITCODE -ne 0)
    {
        throw 'git ls-files misslyckades.'
    }

    return $files
}

Push-Location $RepoRoot
try
{
    Invoke-Step 'Verktyg och pinnad .NET SDK' {
        $dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
        if ($null -eq $dotnet)
        {
            throw 'dotnet saknas på PATH. Installera den SDK som anges i global.json innan grinden körs.'
        }

        $sdkConfiguration = Get-Content -Raw -LiteralPath (Join-Path $RepoRoot 'global.json') | ConvertFrom-Json
        $requiredText = [string]$sdkConfiguration.sdk.version
        $required = [version]$requiredText
        $sdkLines = @(& dotnet --list-sdks)
        if ($LASTEXITCODE -ne 0)
        {
            throw 'dotnet --list-sdks misslyckades.'
        }

        $compatible = @($sdkLines | ForEach-Object {
            if ($_ -match '^\s*(\d+\.\d+\.\d+)')
            {
                $installed = [version]$Matches[1]
                if ($installed.Major -eq $required.Major -and
                    $installed.Minor -eq $required.Minor -and
                    $installed.Build -ge $required.Build)
                {
                    $installed
                }
            }
        })
        if ($compatible.Count -eq 0)
        {
            throw "global.json kräver .NET SDK $requiredText med rollForward=latestFeature. Installerade SDK:er: $($sdkLines -join '; ')"
        }

        $selected = & dotnet --version
        if ($LASTEXITCODE -ne 0)
        {
            throw 'Den pinnade SDK:n kunde inte väljas från repositoryroten.'
        }

        Write-Host ".NET SDK $selected uppfyller global.json ($requiredText, latestFeature)."
    }

    Invoke-Step 'Restore med centralt låsta versioner och sårbarhetskontroll' {
        [xml]$centralPackages = Get-Content -Raw -LiteralPath (Join-Path $RepoRoot 'Directory.Packages.props')
        $central = $centralPackages.Project.PropertyGroup.ManagePackageVersionsCentrally
        if ($central -ne 'true')
        {
            throw 'Central pakethantering måste vara aktiverad i Directory.Packages.props.'
        }

        $floating = @($centralPackages.Project.ItemGroup.PackageVersion | Where-Object {
            $_.Version -match '[*\[\],]' -or [string]::IsNullOrWhiteSpace([string]$_.Version)
        })
        if ($floating.Count -gt 0)
        {
            throw "Centrala paketversioner måste vara exakt pinnade: $($floating.Include -join ', ')"
        }

        $restoreOutput = @(& dotnet restore Vdo.slnx --nologo 2>&1)
        $restoreExit = $LASTEXITCODE
        $restoreOutput | ForEach-Object { Write-Host $_.ToString() }
        if ($restoreExit -ne 0)
        {
            throw "dotnet restore avslutades med slutkod $restoreExit."
        }

        $restoreText = ($restoreOutput | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
        if ($restoreText -match '\bNU190[1-4]\b')
        {
            throw 'Restore rapporterade en NuGet-sårbarhetsvarning (NU1901–NU1904).'
        }

        if (-not $Snabb)
        {
            $scanOutput = @(& dotnet list Vdo.slnx package --vulnerable --include-transitive 2>&1)
            $scanExit = $LASTEXITCODE
            $scanOutput | ForEach-Object { Write-Host $_.ToString() }
            if ($scanExit -ne 0)
            {
                throw "Sårbarhetssökningen avslutades med slutkod $scanExit."
            }

            $scanText = ($scanOutput | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
            if ($scanText -match '(?i)has the following vulnerable packages')
            {
                throw 'Minst ett direkt eller transitivt paket har en känd sårbarhet.'
            }

            if ($scanText -notmatch '(?i)has no vulnerable packages')
            {
                throw 'Sårbarhetssökningens resultat kunde inte tolkas; inget tyst godkännande görs.'
            }

            Write-Host 'Inga kända sårbara direkta eller transitiva paket rapporterades.'
        }
        else
        {
            Write-Host 'Sårbarhetssökningen är ÖVERHOPPAD på grund av -Snabb; restore och NU1901–NU1904-kontrollen kördes.'
        }
    }

    Invoke-Step 'Release-bygge med varningar som fel' {
        Invoke-DotNet @('build', 'Vdo.slnx', '--configuration', 'Release', '--no-restore', '-warnaserror')
    }

    Invoke-Step 'Tester med TRX och kontroll av tomma/avbrutna testvärdar' {
        $resultsDirectory = Join-Path $RepoRoot 'artifacts/local-ci/test-results'
        New-Item -ItemType Directory -Force -Path $resultsDirectory | Out-Null
        Get-ChildItem -LiteralPath $resultsDirectory -Filter '*.trx' -File | Remove-Item -Force

        $testArguments = @(
            'test', 'Vdo.slnx', '--configuration', 'Release', '--no-build',
            '--results-directory', $resultsDirectory,
            '--logger', 'trx'
        )
        $filters = [Collections.Generic.List[string]]::new()
        if (-not $MedPostgres)
        {
            $filters.Add('KraverPostgres!=true')
        }
        # Heavy PostgreSQL load tests run separately after the ordinary modules, never concurrently with them.
        $filters.Add('KraverPostgresLast!=true')
        # Nested SDK restores/builds must not compete with the parallel test assemblies for MSBuild and project outputs.
        $filters.Add('KraverTutorialExecution!=true')

        if (-not $MedScooterCoinSim)
        {
            $filters.Add('KraverScooterCoinSim!=true')
        }

        if (-not $MedFabricSim)
        {
            $filters.Add('KraverFabricSim!=true')
        }
        $filters.Add('KraverFabricNat!=true')
        if (-not $MedAdversarialSweep)
        {
            $filters.Add('KraverAdversarialSweep!=true')
        }
        $filters.Add('KraverDemoBundle!=true')

        if ($filters.Count -gt 0)
        {
            $testArguments += @('--filter', ($filters -join '&'))
        }

        $testOutput = @(& dotnet @testArguments 2>&1)
        $testExit = $LASTEXITCODE
        $testOutput | ForEach-Object { Write-Host $_.ToString() }
        $testText = ($testOutput | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
        if ($testText -match '(?i)(test host process crashed|testhost.*(aborted|crash)|active test run was aborted|test run.*aborted)')
        {
            throw 'En testvärd avbröts eller kraschade; resultatet godkänns aldrig tyst.'
        }

        if ($testExit -ne 0)
        {
            throw "dotnet test avslutades med slutkod $testExit."
        }

        Invoke-IsolatedTestProject `
            -Name 'Kör tutorialtestet isolerat efter de parallella testmodulerna; dess inre restore/build återanvänder inte en upptagen byggserver.' `
            -Project 'tests/Vdo.Docs.Tests/Vdo.Docs.Tests.csproj' `
            -Filter 'KraverTutorialExecution=true' `
            -ResultsDirectory $resultsDirectory

        if ($MedPostgresLast)
        {
            Write-Host 'Kör PostgreSQL-lasttesterna isolerat efter de övriga testmodulerna.'
            $loadArguments = @(
                'test', 'tests/Vdo.Register.PostgreSql.Tests/Vdo.Register.PostgreSql.Tests.csproj',
                '--configuration', 'Release', '--no-build',
                '--filter', 'KraverPostgresLast=true',
                '--results-directory', $resultsDirectory,
                '--logger', 'trx'
            )
            $loadOutput = @(& dotnet @loadArguments 2>&1)
            $loadExit = $LASTEXITCODE
            $loadOutput | ForEach-Object { Write-Host $_.ToString() }
            $loadText = ($loadOutput | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine
            if ($loadText -match '(?i)(test host process crashed|testhost.*(aborted|crash)|active test run was aborted|test run.*aborted)')
            {
                throw 'PostgreSQL-lasttesternas testvärd avbröts eller kraschade; resultatet godkänns aldrig tyst.'
            }
            if ($loadExit -ne 0)
            {
                throw "PostgreSQL-lasttesterna avslutades med slutkod $loadExit."
            }
        }

        if ($MedDemoBundle)
        {
            Invoke-IsolatedTestProject `
                -Name 'Kör demopaketestet isolerat; dess två dotnet publish-kommandon delar projektutdata med tutorialens bygge.' `
                -Project 'tests/Vdo.Demo.Tests/Vdo.Demo.Tests.csproj' `
                -Filter 'KraverDemoBundle=true' `
                -ResultsDirectory $resultsDirectory
        }

        $trxFiles = @(Get-ChildItem -LiteralPath $resultsDirectory -Filter '*.trx' -File | Sort-Object Name)
        if ($trxFiles.Count -eq 0)
        {
            throw 'Inga TRX-resultat skapades; testkörningen kan inte godkännas.'
        }

        foreach ($trx in $trxFiles)
        {
            [xml]$document = Get-Content -Raw -LiteralPath $trx.FullName
            $summary = $document.SelectSingleNode('//*[local-name()="ResultSummary"]')
            $counters = $document.SelectSingleNode('//*[local-name()="Counters"]')
            if ($null -eq $summary -or $null -eq $counters)
            {
                throw "TRX-filen $($trx.Name) saknar resultatsammanfattning; testvärden kan ha avbrutits."
            }

            if ([string]$summary.outcome -ne 'Completed')
            {
                throw "TRX-filen $($trx.Name) har outcome=$($summary.outcome), inte Completed."
            }

            $total = [int]$counters.total
            $executed = [int]$counters.executed
            $passed = [int]$counters.passed
            $failed = [int]$counters.failed
            $skipped = $total - $executed
            if ([int]$counters.aborted -gt 0)
            {
                throw "TRX-filen $($trx.Name) rapporterar avbrutna tester."
            }

            if ($executed -le 0)
            {
                throw "Testassemblyn i $($trx.Name) körde noll tester."
            }

            $testMethod = $document.SelectSingleNode('//*[local-name()="TestMethod"]')
            $assemblyName = if ($null -ne $testMethod -and -not [string]::IsNullOrWhiteSpace([string]$testMethod.codeBase))
            {
                [IO.Path]::GetFileNameWithoutExtension([string]$testMethod.codeBase)
            }
            else
            {
                $trx.BaseName
            }

            $script:AssemblyResults.Add([pscustomobject]@{
                Assembly = $assemblyName
                Executed = $executed
                Passed = $passed
                Failed = $failed
                Skipped = $skipped
            })
            Write-Host ("TESTASSEMBLY {0}: körda={1}, godkända={2}, felaktiga={3}, överhoppade={4}" -f
                $assemblyName, $executed, $passed, $failed, $skipped)
        }

        if (-not $MedPostgres)
        {
            Write-Host 'SVIT ÖVERHOPPAD: PostgreSQL-testerna valdes bort. Aktivera dem uttryckligen med -MedPostgres.'
        }
        else
        {
            Write-Host 'SVIT AKTIVERAD: tester med KraverPostgres=true ingår.'
        }
        if (-not $MedPostgresLast)
        {
            Write-Host 'SVIT ÖVERHOPPAD: PostgreSQL-lasttesterna valdes bort. Aktivera dem uttryckligen med -MedPostgresLast.'
        }
        else
        {
            Write-Host 'SVIT AKTIVERAD: tester med KraverPostgresLast=true ingår.'
        }

        if (-not $MedScooterCoinSim)
        {
            Write-Host 'SVIT ÖVERHOPPAD: ScooterCoin-simulatortesterna valdes bort. Aktivera dem uttryckligen med -MedScooterCoinSim.'
        }
        else
        {
            Write-Host 'SVIT AKTIVERAD: tester med KraverScooterCoinSim=true ingår.'
        }

        if (-not $MedFabricSim)
        {
            Write-Host 'SVIT ÖVERHOPPAD: Fabric-simulatorns tester valdes bort. Aktivera dem uttryckligen med -MedFabricSim.'
            Write-Host 'SVIT ÖVERHOPPAD: Go-chaincodetesterna kräver -MedFabricSim.'
        }
        else
        {
            Write-Host 'SVIT AKTIVERAD: tester med KraverFabricSim=true ingår.'
            $go = Get-Command go -ErrorAction SilentlyContinue
            if ($null -eq $go)
            {
                Write-Host 'SVIT ÖVERHOPPAD: Go saknas på PATH; go test ./chaincode/fabric/... har inte körts och räknas inte som godkänt.'
            }
            else
            {
                $goOutput = @(& go test ./chaincode/fabric/... 2>&1)
                $goExit = $LASTEXITCODE
                $goOutput | ForEach-Object { Write-Host $_.ToString() }
                if ($goExit -ne 0)
                {
                    throw "go test ./chaincode/fabric/... avslutades med slutkod $goExit."
                }
            }
        }
        Write-Host 'SVIT ÖVERHOPPAD: Fabric-live-testerna med KraverFabricNat=true ingår aldrig i den lokala standardgrinden.'
        if (-not $MedAdversarialSweep)
        {
            Write-Host 'SVIT ÖVERHOPPAD: den stora adversariella seed-svepningen valdes bort. Aktivera den uttryckligen med -MedAdversarialSweep.'
        }
        else
        {
            Write-Host 'SVIT AKTIVERAD: tester med KraverAdversarialSweep=true ingår.'
        }
        if (-not $MedDemoBundle)
        {
            Write-Host 'SVIT ÖVERHOPPAD: publicering och körning av demopaketet valdes bort. Aktivera med -MedDemoBundle (KraverDemoBundle=true).'
        }
        else
        {
            Write-Host 'SVIT AKTIVERAD: tester med KraverDemoBundle=true ingår.'
        }
    }

    if ($MedPyVerify)
    {
        Invoke-Step 'Oberoende Python-verifiering av samtliga offlinevektorer' {
            $python = Get-Command python -ErrorAction SilentlyContinue
            if ($null -eq $python)
            {
                Write-Host 'SVIT ÖVERHOPPAD: Python 3.11+ saknas på PATH; pyverify har inte körts och räknas inte som godkänt.'
                return
            }

            $versionText = @(& python --version 2>&1) -join ' '
            if ($LASTEXITCODE -ne 0 -or $versionText -notmatch 'Python\s+(\d+)\.(\d+)' -or
                [int]$Matches[1] -lt 3 -or ([int]$Matches[1] -eq 3 -and [int]$Matches[2] -lt 11))
            {
                Write-Host "SVIT ÖVERHOPPAD: Python 3.11+ krävs; funnen version: $versionText. pyverify har inte körts."
                return
            }

            & python -c "import cryptography, pytest" 2>$null
            if ($LASTEXITCODE -ne 0)
            {
                Write-Host 'SVIT ÖVERHOPPAD: Python-paketen cryptography och pytest krävs; pyverify har inte körts och räknas inte som godkänt.'
                return
            }

            $pyOutput = @(& python -m pytest tools/pyverify -q -p no:cacheprovider 2>&1)
            $pyExit = $LASTEXITCODE
            $pyOutput | ForEach-Object { Write-Host $_.ToString() }
            if ($pyExit -ne 0)
            {
                throw "pyverify/pytest avslutades med slutkod $pyExit."
            }
        }
    }

    Invoke-Step 'Repositoryhygien och hemlighetsmönster' {
        $trackedFiles = @(Get-TrackedFiles)
        $maxBytes = 1MB
        $utf8Strict = [Text.UTF8Encoding]::new($false, $true)
        $forbiddenNames = [Collections.Generic.List[string]]::new()
        $oversizedNames = [Collections.Generic.List[string]]::new()

        foreach ($relative in $trackedFiles)
        {
            $fullPath = Join-Path $RepoRoot $relative
            if (-not (Test-Path -LiteralPath $fullPath -PathType Leaf))
            {
                throw "Spårad fil saknas från arbetsytan: $relative"
            }

            $item = Get-Item -LiteralPath $fullPath
            if ($item.Length -gt $maxBytes)
            {
                $oversizedNames.Add("$relative ($($item.Length) byte)")
            }

            $name = $item.Name
            if ($item.Extension -in @('.pfx', '.key', '.pem') -or $name -ieq 'wallet.dat' -or $name -ieq '.env')
            {
                $forbiddenNames.Add($relative)
            }
        }

        if ($oversizedNames.Count -gt 0)
        {
            throw "Spårade filer över 1 MB: $($oversizedNames -join '; ')"
        }

        if ($forbiddenNames.Count -gt 0)
        {
            throw "Förbjudna nyckel-/plånboks-/miljöfiler: $($forbiddenNames -join '; ')"
        }

        $hygieneRoots = @('test-vectors', 'docs')
        foreach ($root in $hygieneRoots)
        {
            $absoluteRoot = Join-Path $RepoRoot $root
            if (-not (Test-Path -LiteralPath $absoluteRoot -PathType Container))
            {
                continue
            }

            foreach ($file in Get-ChildItem -LiteralPath $absoluteRoot -Recurse -File)
            {
                $bytes = [IO.File]::ReadAllBytes($file.FullName)
                if ($bytes.Length -ge 3 -and $bytes[0] -eq 0xef -and $bytes[1] -eq 0xbb -and $bytes[2] -eq 0xbf)
                {
                    throw "UTF-8 BOM är inte tillåtet: $($file.FullName.Substring($RepoRoot.Length + 1))"
                }

                if ($bytes -contains 0x0d)
                {
                    throw "CR/CRLF är inte tillåtet; använd LF: $($file.FullName.Substring($RepoRoot.Length + 1))"
                }

                try
                {
                    $null = $utf8Strict.GetString($bytes)
                }
                catch
                {
                    throw "Filen är inte giltig UTF-8: $($file.FullName.Substring($RepoRoot.Length + 1)). Detalj: $($_.Exception.Message)"
                }
            }
        }

        # Keep these patterns narrow: configuration assignments only, not prose about forbidden networks.
        $secretRules = @(
            [pscustomobject]@{
                Name = 'mainnet-address-prefix'
                Pattern = '(?im)^\s*["'']?(?:address|bech32|base58)[_-]?prefix["'']?\s*[:=]\s*["'']?(?:mainnet|main|scootercoin-mainnet)[^\r\n]*$'
            },
            [pscustomobject]@{
                Name = 'rpc-password'
                Pattern = '(?im)^\s*["'']?(?:rpc[_-]?password|rpcpassword)["'']?\s*[:=]\s*["'']?(?!(?:synthetic|test|example|dummy|local|changeme|generated|<|\$))[^\r\n"'']+'
            }
        )
        $allowList = [Collections.Generic.List[object]]::new()
        $allowListPath = Join-Path $RepoRoot 'scripts/local-ci-hygien-allowlist.txt'
        if (Test-Path -LiteralPath $allowListPath -PathType Leaf)
        {
            foreach ($line in Get-Content -LiteralPath $allowListPath)
            {
                $trimmed = $line.Trim()
                if ($trimmed.Length -eq 0 -or $trimmed.StartsWith('#'))
                {
                    continue
                }

                if ($trimmed -notmatch '^([^|]+)\|(.+)$')
                {
                    throw "Ogiltig rad i hygienallowlist: $trimmed"
                }

                $allowList.Add([pscustomobject]@{ Rule = $Matches[1]; Path = $Matches[2].Replace('\', '/') })
            }
        }

        $secretFindings = [Collections.Generic.List[string]]::new()
        foreach ($relative in $trackedFiles)
        {
            $normalized = $relative.Replace('\', '/')
            $text = [IO.File]::ReadAllText((Join-Path $RepoRoot $relative))
            foreach ($rule in $secretRules)
            {
                $allowed = @($allowList | Where-Object {
                    $_.Rule -eq $rule.Name -and $_.Path -eq $normalized
                }).Count -gt 0
                if (-not $allowed -and $text -match $rule.Pattern)
                {
                    $secretFindings.Add("${normalized}:$($rule.Name)")
                }
            }
        }

        if ($secretFindings.Count -gt 0)
        {
            throw "Möjliga mainnet-/RPC-hemligheter hittades: $($secretFindings -join '; '). Använd syntetiska värden eller en dokumenterad, exakt allowlist-rad."
        }

        Write-Host "Hygien OK för $($trackedFiles.Count) spårade filer; docs/ och test-vectors/ är UTF-8 utan BOM med LF."
    }

    Invoke-Step 'Guldvektorer är oförändrade efter testgenerering' {
        & git diff --exit-code -- test-vectors
        if ($LASTEXITCODE -ne 0)
        {
            throw 'En vektorgenerator ändrade spårade guldvektorer. Granska och committera avsiktliga formatändringar som en ny version.'
        }

        $vectorStatus = @(& git status --porcelain --untracked-files=all -- test-vectors)
        if ($LASTEXITCODE -ne 0)
        {
            throw 'git status för test-vectors misslyckades.'
        }

        if ($vectorStatus.Count -gt 0)
        {
            throw "Ospårade eller ändrade vektorfiler finns efter testkörningen: $($vectorStatus -join '; ')"
        }

        Write-Host 'Inga vektorändringar uppstod; befintliga guldvektorer är desamma som de committerade.'
    }

    Write-Host ''
    Write-Host 'LOKAL CI-GRIND GODKÄND'
    foreach ($step in $script:StepResults)
    {
        Write-Host ("  Steg {0}: {1} — {2}" -f $step.Step, $step.Duration, $step.Name)
    }

    foreach ($assembly in $script:AssemblyResults)
    {
        Write-Host ("  {0}: {1} godkända, {2} felaktiga, {3} överhoppade ({4} körda)" -f
            $assembly.Assembly, $assembly.Passed, $assembly.Failed, $assembly.Skipped, $assembly.Executed)
    }
}
finally
{
    Pop-Location
}

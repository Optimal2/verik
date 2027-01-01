# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

# Creates unsigned, self-contained Verik demo bundles. Run with PowerShell 7.
# End-to-end verification is opt-in: local-ci.ps1 -MedDemoBundle or xUnit trait KraverDemoBundle=true.
param(
    [ValidateSet('win-x64', 'osx-arm64', 'osx-x64', 'linux-x64')]
    [string[]]$Runtime = @('win-x64', 'osx-arm64', 'osx-x64', 'linux-x64'),
    [string]$OutputDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new()
$OutputEncoding = [Text.UTF8Encoding]::new()
if (Test-Path Variable:PSNativeCommandUseErrorActionPreference)
{
    $PSNativeCommandUseErrorActionPreference = $false
}

Add-Type -AssemblyName System.IO.Compression
$RepoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
if ([string]::IsNullOrWhiteSpace($OutputDirectory))
{
    $OutputDirectory = Join-Path $RepoRoot 'artifacts/demo-bundle'
}
else
{
    $OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
}

$Runtime = @($Runtime | Sort-Object -Unique)
$Utf8NoBom = [Text.UTF8Encoding]::new($false)

function Get-CurrentRuntime
{
    $architecture = [Runtime.InteropServices.RuntimeInformation]::OSArchitecture
    $suffix = switch ($architecture)
    {
        'X64' { 'x64' }
        'Arm64' { 'arm64' }
        default { throw "Unsupported build-machine architecture: $architecture" }
    }

    if ([Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::Windows))
    {
        return "win-$suffix"
    }

    if ([Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::OSX))
    {
        return "osx-$suffix"
    }

    if ([Runtime.InteropServices.RuntimeInformation]::IsOSPlatform([Runtime.InteropServices.OSPlatform]::Linux))
    {
        return "linux-$suffix"
    }

    throw 'Unsupported build-machine operating system.'
}

function Get-ExecutablePath
{
    param(
        [Parameter(Mandatory)][string]$Directory,
        [Parameter(Mandatory)][string]$Name
    )

    $extension = if ($IsWindows) { '.exe' } else { '' }
    return Join-Path $Directory ($Name + $extension)
}

function Invoke-DotNetPublish
{
    param(
        [Parameter(Mandatory)][string]$Project,
        [Parameter(Mandatory)][string]$TargetRuntime,
        [Parameter(Mandatory)][string]$Destination
    )

    $arguments = @(
        'publish', $Project,
        '--configuration', 'Release',
        '--runtime', $TargetRuntime,
        '--self-contained', 'true',
        '--output', $Destination,
        '--nologo',
        '-p:DebugType=None',
        '-p:DebugSymbols=false',
        '-p:DeterministicSourcePaths=true',
        '-p:ContinuousIntegrationBuild=true',
        "-p:PathMap=$RepoRoot=/."
    )
    Write-Host "Publishing $TargetRuntime $(Split-Path $Project -Leaf)..."
    $output = @(& dotnet @arguments 2>&1)
    $exitCode = $LASTEXITCODE
    $output | ForEach-Object { Write-Host $_.ToString() }
    if ($exitCode -ne 0)
    {
        throw "dotnet publish failed with exit code $exitCode for $TargetRuntime."
    }
}

function Wait-DemoState
{
    param(
        [Parameter(Mandatory)][Diagnostics.Process]$Process,
        [Parameter(Mandatory)][string]$BaseUrl
    )

    for ($attempt = 0; $attempt -lt 120; $attempt++)
    {
        if ($Process.HasExited)
        {
            $errorText = $Process.StandardError.ReadToEnd()
            throw "The demo exited before becoming ready (exit code $($Process.ExitCode)): $errorText"
        }

        try
        {
            $state = Invoke-RestMethod -Method Get -Uri "$BaseUrl/demo/api/state" -TimeoutSec 2
            if ($state.service_running -eq $true)
            {
                return $state
            }
        }
        catch
        {
            # The bounded loop tolerates only startup connection failures.
        }

        Start-Sleep -Milliseconds 250
    }

    throw 'The demo did not become ready within 30 seconds.'
}

function Invoke-DemoPost
{
    param(
        [Parameter(Mandatory)][string]$BaseUrl,
        [Parameter(Mandatory)][string]$Path
    )

    return Invoke-RestMethod -Method Post -Uri ($BaseUrl + $Path) -ContentType 'application/json' -Body '{}' -TimeoutSec 30
}

function New-SyntheticSample
{
    param(
        [Parameter(Mandatory)][string]$DemoPath,
        [Parameter(Mandatory)][string]$CliPath,
        [Parameter(Mandatory)][string]$WorkingRoot,
        [Parameter(Mandatory)][string]$SampleDirectory
    )

    New-Item -ItemType Directory -Force -Path $WorkingRoot, $SampleDirectory | Out-Null
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $port = ([Net.IPEndPoint]$listener.LocalEndpoint).Port
    $listener.Stop()
    $baseUrl = "http://127.0.0.1:$port"
    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $DemoPath
    $startInfo.WorkingDirectory = Split-Path $DemoPath -Parent
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.ArgumentList.Add('--Demo:Url')
    $startInfo.ArgumentList.Add($baseUrl)
    $startInfo.ArgumentList.Add('--Demo:WorkingDirectory')
    $startInfo.ArgumentList.Add($WorkingRoot)
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $startInfo
    try
    {
        if (-not $process.Start())
        {
            throw 'The demo process could not be started for sample generation.'
        }

        $null = Wait-DemoState -Process $process -BaseUrl $baseUrl
        $null = Invoke-DemoPost -BaseUrl $baseUrl -Path '/demo/api/issue'
        $null = Invoke-DemoPost -BaseUrl $baseUrl -Path '/demo/api/transfer'
        $export = Invoke-DemoPost -BaseUrl $baseUrl -Path '/demo/api/export'
        if ($export.result.verification.result -ne 'VALID_AS_EXPORTED')
        {
            throw 'The generated sample did not verify during export.'
        }

        $proofPath = Join-Path $SampleDirectory 'sample.vdo-proof.json'
        Invoke-WebRequest -Uri "$baseUrl/demo/api/proof/original" -OutFile $proofPath -TimeoutSec 30
        $trustFiles = @(Get-ChildItem -LiteralPath $WorkingRoot -Recurse -Filter 'trust-archive.json' -File)
        if ($trustFiles.Count -ne 1)
        {
            throw "Expected one generated trust archive, found $($trustFiles.Count)."
        }

        $trustPath = Join-Path $SampleDirectory 'sample-trust-archive.json'
        Copy-Item -LiteralPath $trustFiles[0].FullName -Destination $trustPath
        $verification = @(& $CliPath 'verify' $proofPath '--trust' $trustPath '--json' 2>&1)
        $verificationExit = $LASTEXITCODE
        $verification | ForEach-Object { Write-Host $_.ToString() }
        if ($verificationExit -ne 0 -or ($verification -join [Environment]::NewLine) -notmatch 'VALID_AS_EXPORTED')
        {
            throw "The published CLI rejected the generated sample (exit code $verificationExit)."
        }
    }
    finally
    {
        if ($null -ne $process -and -not $process.HasExited)
        {
            $process.Kill($true)
            $null = $process.WaitForExit(5000)
        }

        $process.Dispose()
        if (Test-Path -LiteralPath $WorkingRoot)
        {
            Remove-Item -LiteralPath $WorkingRoot -Recurse -Force
        }
    }
}

function Write-StartHere
{
    param(
        [Parameter(Mandatory)][string]$Destination,
        [Parameter(Mandatory)][string]$TargetRuntime,
        [Parameter(Mandatory)][string]$Commit
    )

    $windows = $TargetRuntime -eq 'win-x64'
    $demoCommand = if ($windows) { '.\Vdo.Demo.exe' } else { './Vdo.Demo' }
    $cliCommand = if ($windows) { '.\vdo.exe' } else { './vdo' }
    $lines = [Collections.Generic.List[string]]::new()
    $lines.Add('VERIK SELF-CONTAINED DEMO')
    $lines.Add('')
    $lines.Add("Platform: $TargetRuntime")
    $lines.Add("Source commit: $Commit")
    $lines.Add('All identities and certificates are synthetic. No network access is needed at run time.')
    $lines.Add('This bundle is unsigned and is not notarised. It has no installer.')
    $lines.Add('')
    if (-not $windows)
    {
        $bundleName = "verik-demo-$TargetRuntime"
        $lines.Add('1. Unzip the platform archive and open a terminal in the extracted folder:')
        $lines.Add("   unzip $bundleName.zip -d $bundleName")
        $lines.Add("   cd $bundleName")
        $lines.Add('')
        if ($TargetRuntime.StartsWith('osx-', [StringComparison]::Ordinal))
        {
            $lines.Add('2. If macOS Gatekeeper blocks this unsigned, not-notarised local build, clear its quarantine attribute:')
            $lines.Add('   xattr -dr com.apple.quarantine .')
            $lines.Add('')
            $lines.Add('3. Make the local executables runnable:')
        }
        else
        {
            $lines.Add('2. Make the local executables runnable:')
        }

        $lines.Add('   chmod +x ./Vdo.Demo ./vdo')
        $lines.Add('')
    }

    $lines.Add('Start the demo:')
    $lines.Add("   $demoCommand")
    $lines.Add('')
    $lines.Add('Open this address in a browser:')
    $lines.Add('   http://127.0.0.1:5090/?lang=en')
    $lines.Add('')
    $lines.Add('Stop the demo by pressing Ctrl+C in the same terminal.')
    $lines.Add('Temporary synthetic keys and working data are created in per-user app-data (or temp) and removed on exit.')
    $lines.Add('The demo and its embedded service bind loopback addresses only.')
    $lines.Add('')
    $lines.Add('Verify the included synthetic exported proof completely offline:')
    $lines.Add("   $cliCommand verify sample.vdo-proof.json --trust sample-trust-archive.json --lang en")
    $lines.Add('Expected result: VALID_AS_EXPORTED (exit code 0).')
    $lines.Add('This validates the exported history, not the current register state or business-claim truth.')
    $lines.Add('')
    $lines.Add('Documentation is in docs/en/. No repository or .NET SDK is required.')
    $lines.Add('Licence: Apache-2.0. See LICENSE, NOTICE and THIRD-PARTY-NOTICES.md in this folder.')
    [IO.File]::WriteAllText($Destination, (($lines -join "`n") + "`n"), $Utf8NoBom)
}

function Assert-BundleClean
{
    param([Parameter(Mandatory)][string]$Directory)

    $needles = [Collections.Generic.List[string]]::new()
    foreach ($candidate in @(
        $RepoRoot,
        $RepoRoot.Replace('\', '/'),
        [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile),
        [Environment]::UserName,
        [Environment]::MachineName))
    {
        if (-not [string]::IsNullOrWhiteSpace($candidate) -and $candidate.Length -ge 3 -and
            -not $needles.Contains($candidate))
        {
            $needles.Add($candidate)
        }
    }

    foreach ($file in Get-ChildItem -LiteralPath $Directory -Recurse -File)
    {
        $bytes = [IO.File]::ReadAllBytes($file.FullName)
        foreach ($encoding in @([Text.Encoding]::UTF8, [Text.Encoding]::Unicode))
        {
            $text = $encoding.GetString($bytes)
            foreach ($needle in $needles)
            {
                if ($text.IndexOf($needle, [StringComparison]::OrdinalIgnoreCase) -ge 0)
                {
                    throw "Bundle hygiene scan found a build-machine path, user or machine name in $($file.FullName)."
                }
            }
        }
    }

    foreach ($relative in @('START-HERE.txt', 'sample.vdo-proof.json', 'sample-trust-archive.json'))
    {
        $text = [IO.File]::ReadAllText((Join-Path $Directory $relative))
        if ($text.IndexOf('private_key', [StringComparison]::OrdinalIgnoreCase) -ge 0)
        {
            throw "Bundle hygiene scan found private key material in $relative."
        }
    }

    Write-Host "Bundle scan passed: no build-machine profile path, repository path, user name or machine name found."
}

function New-DeterministicZip
{
    param(
        [Parameter(Mandatory)][string]$Directory,
        [Parameter(Mandatory)][string]$ZipPath
    )

    if (Test-Path -LiteralPath $ZipPath)
    {
        Remove-Item -LiteralPath $ZipPath -Force
    }

    $stream = [IO.File]::Open($ZipPath, [IO.FileMode]::CreateNew)
    try
    {
        $archive = [IO.Compression.ZipArchive]::new($stream, [IO.Compression.ZipArchiveMode]::Create, $false)
        try
        {
            $files = [Collections.Generic.List[IO.FileInfo]]::new()
            foreach ($file in Get-ChildItem -LiteralPath $Directory -Recurse -File)
            {
                $files.Add($file)
            }

            $files.Sort([Comparison[IO.FileInfo]] {
                param($left, $right)
                return [StringComparer]::Ordinal.Compare($left.FullName, $right.FullName)
            })
            foreach ($file in $files)
            {
                $relative = $file.FullName.Substring($Directory.Length).TrimStart('\', '/').Replace('\', '/')
                $entry = $archive.CreateEntry($relative, [IO.Compression.CompressionLevel]::Optimal)
                $entry.LastWriteTime = [DateTimeOffset]::new(2000, 1, 1, 0, 0, 0, [TimeSpan]::Zero)
                $isExecutable = $relative -in @('Vdo.Demo', 'vdo')
                $modeText = if ($isExecutable) { '755' } else { '644' }
                $entry.ExternalAttributes = [Convert]::ToInt32($modeText, 8) -shl 16
                $input = [IO.File]::OpenRead($file.FullName)
                try
                {
                    $output = $entry.Open()
                    try
                    {
                        $input.CopyTo($output)
                    }
                    finally
                    {
                        $output.Dispose()
                    }
                }
                finally
                {
                    $input.Dispose()
                }
            }
        }
        finally
        {
            $archive.Dispose()
        }
    }
    finally
    {
        $stream.Dispose()
    }
}

$currentRuntime = Get-CurrentRuntime
if ($currentRuntime -notin @('win-x64', 'osx-arm64', 'osx-x64', 'linux-x64'))
{
    throw "The current runtime $currentRuntime is not supported for sample generation."
}

$commit = (& git -C $RepoRoot rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or $commit -notmatch '^[0-9a-f]{40}$')
{
    throw 'Could not resolve the source commit hash.'
}

New-Item -ItemType Directory -Force -Path $OutputDirectory | Out-Null
$scratchRoot = Join-Path ([IO.Path]::GetTempPath()) ("verik-demo-bundle-" + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Force -Path $scratchRoot | Out-Null
try
{
    foreach ($targetRuntime in $Runtime)
    {
        $destination = Join-Path $OutputDirectory $targetRuntime
        if (Test-Path -LiteralPath $destination)
        {
            Remove-Item -LiteralPath $destination -Recurse -Force
        }

        New-Item -ItemType Directory -Force -Path $destination | Out-Null
        Invoke-DotNetPublish -Project (Join-Path $RepoRoot 'src/Vdo.Demo/Vdo.Demo.csproj') -TargetRuntime $targetRuntime -Destination $destination
        Invoke-DotNetPublish -Project (Join-Path $RepoRoot 'src/Vdo.Cli/Vdo.Cli.csproj') -TargetRuntime $targetRuntime -Destination $destination
        Get-ChildItem -LiteralPath $destination -Filter '*.pdb' -File | Remove-Item -Force
        if (-not $IsWindows -and $targetRuntime -eq $currentRuntime)
        {
            & chmod 755 (Get-ExecutablePath -Directory $destination -Name 'Vdo.Demo') (Get-ExecutablePath -Directory $destination -Name 'vdo')
            if ($LASTEXITCODE -ne 0)
            {
                throw "chmod failed for $targetRuntime."
            }
        }
    }

    $sampleHostDirectory = Join-Path $OutputDirectory $currentRuntime
    if ($currentRuntime -notin $Runtime)
    {
        $sampleHostDirectory = Join-Path $scratchRoot $currentRuntime
        New-Item -ItemType Directory -Force -Path $sampleHostDirectory | Out-Null
        Invoke-DotNetPublish -Project (Join-Path $RepoRoot 'src/Vdo.Demo/Vdo.Demo.csproj') -TargetRuntime $currentRuntime -Destination $sampleHostDirectory
        Invoke-DotNetPublish -Project (Join-Path $RepoRoot 'src/Vdo.Cli/Vdo.Cli.csproj') -TargetRuntime $currentRuntime -Destination $sampleHostDirectory
        if (-not $IsWindows)
        {
            & chmod 755 (Get-ExecutablePath -Directory $sampleHostDirectory -Name 'Vdo.Demo') (Get-ExecutablePath -Directory $sampleHostDirectory -Name 'vdo')
            if ($LASTEXITCODE -ne 0)
            {
                throw 'chmod failed for the sample-generation host.'
            }
        }
    }

    $sampleDirectory = Join-Path $scratchRoot 'sample'
    New-SyntheticSample `
        -DemoPath (Get-ExecutablePath -Directory $sampleHostDirectory -Name 'Vdo.Demo') `
        -CliPath (Get-ExecutablePath -Directory $sampleHostDirectory -Name 'vdo') `
        -WorkingRoot (Join-Path $scratchRoot 'working') `
        -SampleDirectory $sampleDirectory

    $documents = @('overview.md', 'demo.md', 'sql-anchoring.md', 'threat-model.md', 'scootercoin.md', 'keys.md')
    foreach ($targetRuntime in $Runtime)
    {
        $destination = Join-Path $OutputDirectory $targetRuntime
        $documentationDirectory = Join-Path $destination 'docs/en'
        New-Item -ItemType Directory -Force -Path $documentationDirectory | Out-Null
        foreach ($document in $documents)
        {
            $source = Join-Path $RepoRoot "docs/en/$document"
            if (Test-Path -LiteralPath $source -PathType Leaf)
            {
                Copy-Item -LiteralPath $source -Destination (Join-Path $documentationDirectory $document)
            }
        }

        Copy-Item -LiteralPath (Join-Path $sampleDirectory 'sample.vdo-proof.json') -Destination $destination
        Copy-Item -LiteralPath (Join-Path $sampleDirectory 'sample-trust-archive.json') -Destination $destination
        foreach ($licenceFile in @('LICENSE', 'NOTICE', 'THIRD-PARTY-NOTICES.md'))
        {
            Copy-Item -LiteralPath (Join-Path $RepoRoot $licenceFile) -Destination $destination
        }
        Write-StartHere -Destination (Join-Path $destination 'START-HERE.txt') -TargetRuntime $targetRuntime -Commit $commit
        Assert-BundleClean -Directory $destination

        $zipPath = Join-Path $OutputDirectory "verik-demo-$targetRuntime.zip"
        New-DeterministicZip -Directory $destination -ZipPath $zipPath
        $hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
        $hashPath = "$zipPath.sha256"
        [IO.File]::WriteAllText($hashPath, "$hash  $([IO.Path]::GetFileName($zipPath))`n", $Utf8NoBom)
        $size = (Get-Item -LiteralPath $zipPath).Length
        Write-Host ("Created {0} ({1:N2} MiB)" -f $zipPath, ($size / 1MB))
    }
}
finally
{
    if (Test-Path -LiteralPath $scratchRoot)
    {
        Remove-Item -LiteralPath $scratchRoot -Recurse -Force
    }
}

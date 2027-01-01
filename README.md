# Verik

Verik is a platform for verifiable digital objects. It issues, transfers, revokes, exports and verifies digital
certificates that are represented by signed, versioned objects and append-only event histories. An exported proof can
be verified offline, without the service that issued it.

[English overview](docs/en/overview.md) · [Verik in brief](docs/en/in-brief.md) ·
[På svenska](#på-svenska)

Developed by Optimal2 AB. Licensed under the [Apache License 2.0](LICENSE).

## Status

Verik is early-stage software. It has not been used in production, and the cryptographic code has not had an
independent security audit. All examples, test vectors and tests use synthetic data.

What works today:

- **Core formats and signatures.** `vdo-object-v1` and `vdo-proof-v1` with RFC 8785 canonical JSON, SHA-256,
  Ed25519 and ECDSA P-256 signatures, and an optional, explicitly enabled profile with hybrid Ed25519 + ML-DSA-44
  signatures (`ed25519-mldsa44-v1`).
- **Offline verification.** A .NET command-line verifier (`vdo verify`) and an independent Python verifier
  (`tools/pyverify`) that is written from the format specification.
- **Registers behind one contract.** An in-memory reference register and a PostgreSQL register, both covered by a
  shared conformance suite.
- **Service API and local demo.** A v1 HTTP API with development-only authentication, and a browser demo that runs
  on loopback with no database or external service.

What has only been exercised in local test environments:

- **Hyperledger Fabric.** The adapter and the Go chaincode are tested against an in-process simulator and Go unit
  tests. A local two-organisation test network is defined under `deploy/local/fabric`, but the live-network tests
  are not part of the default test run.
- **Anchoring in a public chain (optional).** Verik can anchor event hashes, or the Merkle root of a batch of
  PostgreSQL events, in a transaction on a ScooterCoin chain. This is opt-in and is not needed by the core. It has
  been tested against the simulator in this repository and against isolated local regtest nodes on one machine. It
  has never been run against a main network; main-network use is disabled in all shipped configuration.

What is missing for real use: production authentication and tenant handling, key management (hardware-backed
storage, distribution of trusted keys, automatic rotation), high-availability operation and an external review.
See [Verik in brief](docs/en/in-brief.md) and the [threat model](docs/en/threat-model.md) for the measured results
and the known limits. Development and testing have been done on Windows; Linux and macOS are untested.

## What a proof does and does not show

`VALID_AS_EXPORTED` means that the exported object, complete hash-linked history, signatures, explicit trust archive
and register receipts were valid at export time. Editing signed content, including a one-byte claim change, is
detectable. An optional payload check can also compare an external file's exact bytes and size with its signed binding.

The result does **not** establish the current register state, current best chain, truth of business claims or approval
to use a revoked object. It is not a production deployment assessment, an independent audit of the register operator
or proof of real-node consensus. The trust archive is an explicit input: an embedded public key is not trusted merely
because it is present.

## Quickstart

Prerequisite: the .NET 10 SDK selected by `global.json`. Use Windows PowerShell or PowerShell 7, and run the commands
from the repository root. No database, node, Docker container or external service is involved.

### 1. Run the demo

```powershell
dotnet run --project src/Vdo.Demo/Vdo.Demo.csproj --configuration Release
```

Open <http://127.0.0.1:5090/?lang=en>. Select **Issue synthetic certificate**, **Transfer to Bob**, and **Export and
verify**. The last step shows `VALID_AS_EXPORTED`; **Show technical details** exposes the actual HTTP exchange and
verifier result. Select **Verify tampered copy** to see a one-byte edit rejected, then **Verify untouched original**
to confirm that the original proof still passes. For the end-to-end SQL event-batch anchor flow, open
<http://127.0.0.1:5090/?lang=en#sql-anchoring>. Its SQL store and chain are explicitly simulated and work offline; the
batch Merkle code and proof verifier are the real implementations.

Stop the demo with **Ctrl+C** in its terminal. The browser UI performs no cryptographic or register verification, and
private keys never go to the browser.

### 2. Verify one checked-in proof offline

This command uses a synthetic memory-register proof and its matching public trust archive. It does not need the demo,
the service or network access.

```powershell
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- verify test-vectors/offline/active.vdo-proof.json --trust test-vectors/offline/trust-archive.json --lang en
```

Expected first line:

```text
Result: VALID_AS_EXPORTED
```

The proof covers the history at export time; the current register state has not been checked.

## Build and test

```powershell
dotnet build Vdo.slnx --configuration Release
pwsh -NoProfile -File scripts/local-ci.ps1
```

`scripts/local-ci.ps1` is the complete gate: SDK check, restore, vulnerability scan, build with warnings as errors,
tests, repository hygiene and golden-vector check. It runs the suites that need no extra software. Suites that need
a local PostgreSQL installation, the chain simulator, the Fabric simulator and Go are opt-in:

```powershell
pwsh -NoProfile -File scripts/local-ci.ps1 -MedPostgres -MedScooterCoinSim -MedFabricSim
```

Run the gate instead of a bare `dotnet test`: without its filters, the PostgreSQL suites fail on a machine that has no
local PostgreSQL. A skipped suite is reported as skipped, never as passed. The script output is in Swedish. See
[the local CI guide](docs/drift/lokal-ci.md) (Swedish) for the details.

The Python verifier has its own tests (Python 3.11+, `cryptography` and `pytest`):

```powershell
python -m pytest tools/pyverify -q -p no:cacheprovider
```

## Choosing English output

- In the browser, open `?lang=en` or select **EN**. The URL choice takes precedence over the saved browser choice.
- In the CLI, add `--lang en` for English labels and descriptions. Alternatively, set the environment variable
  `VDO_LANG` to `en`; an explicit `--lang` flag takes precedence. The CLI default is Swedish. Stable result and error
  codes, hashes and JSON field names are not translated.
- The HTTP API returns English problem titles by default. Send the standard `Accept-Language: en` header to request
  English explicitly; stable API error codes are language-independent.

## If you received a self-contained demo bundle

Open `START-HERE.txt` in the extracted bundle. It contains the English start, stop and offline-verification commands
for your platform, plus the macOS instructions for making the executables runnable and clearing the quarantine
attribute on this unsigned, not-notarised local build. The bundle includes English guides under `docs/en/`, a synthetic
proof and its public trust archive; neither the repository nor a .NET SDK is required at run time.

The repository commands above have been run on Windows. The macOS commands in `START-HERE.txt` are untested on macOS;
building an executable for macOS is not a runtime test of that platform.

## Documentation

English:

- [Verik in brief](docs/en/in-brief.md): plain-language overview of what Verik does, what anchoring adds and what
  has been measured.
- [English overview](docs/en/overview.md): architecture and per-register guarantees.
- [Local demo walkthrough](docs/en/demo.md): every button, register choice and observed result.
- [Executable CLI and service API tutorial](docs/en/tutorial.md): a longer end-to-end flow with synthetic keys.
- [v1 API reference](docs/en/api.md): routes, schemas, status codes and stable errors.
- [`vdo-proof-v1` format](docs/en/spec/vdo-proof-v1.md): the normative English export format.
- [Key rotation and compromise](docs/en/keys.md): historical verification and its current limits.
- [Threat model](docs/en/threat-model.md): which threats are addressed and which are not.

Swedish: the architecture specification, protocol documents and operating guides are written in Swedish. Start with
the [documentation index](docs/README.md).

## Contributing and security

- [CONTRIBUTING.md](CONTRIBUTING.md): how to build, test and propose changes.
- [SECURITY.md](SECURITY.md): how to report a vulnerability privately.
- [CODE_OF_CONDUCT.md](CODE_OF_CONDUCT.md).

## Licence

Copyright 2026-2027 Optimal2 AB. Licensed under the Apache License, Version 2.0; see [LICENSE](LICENSE) and
[NOTICE](NOTICE). Third-party material and dependency licences are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

## På svenska

Verik är en plattform för verifierbara digitala objekt. Den utfärdar, överlåter, återkallar och verifierar digitala
certifikat ovanpå ett register som väljs per installation: en SQL-databas (PostgreSQL först), en privat kedja med
behörighetsstyrning (Hyperledger Fabric) eller, som fristående tillval, ankring i en publik kedja. Kärnan är densamma
för alla tre, och ett exporterat bevis går att verifiera utan tillgång till tjänsten.

Verik är i ett tidigt skede. Plattformen är inte använd i drift och den kryptografiska koden är inte oberoende
granskad. Allt är prövat med syntetiska data; ankringen är bara körd mot simulator och isolerade lokala testnoder.

Börja med [Verik i korthet](docs/oversikt.md). Arkitekturen finns i [docs/arkitektur.md](docs/arkitektur.md) och
övriga dokument i [dokumentindexet](docs/README.md). Verik utvecklas av Optimal2 AB under Apache-licensen 2.0.

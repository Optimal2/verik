# Contributing to Verik

Thank you for your interest. Verik is early-stage software maintained by Optimal2 AB. Issues and pull requests are
welcome.

## Before you start

- For a suspected vulnerability, follow [SECURITY.md](SECURITY.md). Do not open a public issue.
- For a larger change, open an issue first and describe the problem and the approach. `docs/arkitektur.md` (Swedish)
  is the specification. When code and specification disagree, report it; do not silently change either.

## Build and test

Prerequisites: the .NET 10 SDK selected by `global.json` and PowerShell 7. Optional suites also need a local
PostgreSQL installation (`initdb` and `pg_ctl` on `PATH`, or `VDO_PG_BIN` set to its `bin` directory) and Go 1.23 or
later.

```powershell
dotnet build Vdo.slnx --configuration Release
pwsh -NoProfile -File scripts/local-ci.ps1
pwsh -NoProfile -File scripts/local-ci.ps1 -MedPostgres -MedScooterCoinSim -MedFabricSim
python -m pytest tools/pyverify -q -p no:cacheprovider
```

`scripts/local-ci.ps1` must pass before a pull request is merged. Its output is in Swedish; the steps are described
in `docs/drift/lokal-ci.md`. Test fixtures write temporary data under the system temporary directory, or under the
directory named by the `VERIK_TEST_SCRATCH` environment variable when it is set.

## Rules for changes

- **Synthetic data only.** No customer data, no real certificates, no personal data, no real keys. Test keys are
  generated at test time or are published test vectors.
- **No contact with live networks.** Tests and tools must not contact a main network, a public test chain, an
  exchange, an explorer or a staking service. Chain adapters are developed against local or simulated networks.
- **Tests with every change.** A change comes with tests that fail when the behaviour is broken.
- **One conformance suite.** The register contract has one shared conformance suite. An adapter is done when the
  suite passes against it unchanged.
- **Formats are versioned.** A change to a serialised object, proof or receipt format is a new version, never an
  edit of an existing one. Committed golden vectors are not changed silently.
- **No secrets.** Keys, passwords and connection strings with passwords are never committed.
- **Style.** Code, identifiers and comments are in English. Line endings are LF and text is UTF-8 without BOM
  (`.gitattributes`, `.editorconfig`). The build treats warnings as errors.
- **Source headers.** New source files start with `SPDX-License-Identifier: Apache-2.0` and a copyright line.
- **Documentation.** The English guides are under `docs/en/`. The architecture, protocol and operating documents
  are in Swedish.

## Licence of contributions

Verik is licensed under the Apache License, Version 2.0. Unless you explicitly state otherwise, any contribution you
intentionally submit for inclusion in Verik is licensed under the terms of that licence, as described in section 5
of the licence, without any additional terms or conditions. There is no contributor licence agreement.

Only submit work that you have the right to submit under these terms. If a contribution includes third-party
material, say so in the pull request and add it to `THIRD-PARTY-NOTICES.md`.

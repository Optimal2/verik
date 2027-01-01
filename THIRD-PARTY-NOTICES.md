# Third-party notices

Verik is licensed under the Apache License, Version 2.0 (see `LICENSE` and `NOTICE`). This file lists
third-party material that is included in the repository and the dependencies that a build resolves.
Nothing listed here is under a copyleft licence.

The package lists were produced from the resolved dependency graphs (`dotnet list package
--include-transitive` after `dotnet restore`, and `go list -deps -test ./...`). NuGet licences are the
licence expressions in each package's own `.nuspec`; Go licences were read from the licence file in
each downloaded module. This is a technical inventory, not legal advice.

## Material included in this repository

| Material | Location | Origin | Licence |
|---|---|---|---|
| Subset of the Hyperledger Fabric protocol definitions (modified) | `src/Vdo.Register.Fabric/Protos/` | <https://github.com/hyperledger/fabric-protos>, copyright the Hyperledger Fabric contributors | Apache-2.0 |
| Ed25519 test vectors | `test-vectors/crypto/rfc8032-ed25519.json` | RFC 8032, section 7.1 (IETF) | Published test vectors; see the IETF Trust Legal Provisions |
| ML-DSA-44 signature verification vector | `test-vectors/crypto/mldsa44-acvp-sigver.json` | NIST ACVP, as redistributed by `cryptography-vectors` 49.0.0 | NIST test data (United States Government work); `cryptography-vectors` is Apache-2.0 OR BSD-3-Clause |

No third-party fonts, icons, images or JavaScript libraries are included. The demo web page uses system
fonts and its own scripts.

## NuGet packages

Scope `runtime` means the package is referenced by a project under `src/` or `deploy/local/*/src/`.
Scope `test` means it is referenced only by test and benchmark projects. `Grpc.Tools` is a build-time
code generator and is not part of the build output.

| Package | Version | Licence | Scope | Reference |
|---|---|---|---|---|
| BouncyCastle.Cryptography | 2.6.2 | MIT | runtime | direct |
| Google.Protobuf | 3.32.1 | BSD-3-Clause | runtime | direct |
| Grpc.Core.Api | 2.71.0 | Apache-2.0 | runtime | transitive |
| Grpc.Net.Client | 2.71.0 | Apache-2.0 | runtime | direct |
| Grpc.Net.Common | 2.71.0 | Apache-2.0 | runtime | transitive |
| Grpc.Tools | 2.71.0 | Apache-2.0 | runtime | direct |
| Microsoft.AspNetCore.Mvc.Testing | 10.0.0 | MIT | test | direct |
| Microsoft.AspNetCore.TestHost | 10.0.0 | MIT | test | transitive |
| Microsoft.CodeCoverage | 17.14.1 | MIT | test | transitive |
| Microsoft.Extensions.DependencyInjection.Abstractions | 10.0.0 | MIT | runtime | transitive |
| Microsoft.Extensions.DependencyModel | 10.0.0 | MIT | test | transitive |
| Microsoft.Extensions.Logging.Abstractions | 6.0.0 | MIT | runtime | transitive |
| Microsoft.Extensions.Logging.Abstractions | 10.0.0 | MIT | runtime | transitive |
| Microsoft.NET.Test.Sdk | 17.14.1 | MIT | test | direct |
| Microsoft.TestPlatform.ObjectModel | 17.14.1 | MIT | test | transitive |
| Microsoft.TestPlatform.TestHost | 17.14.1 | MIT | test | transitive |
| Newtonsoft.Json | 13.0.3 | MIT | test | transitive |
| Npgsql | 10.0.0 | PostgreSQL | runtime | direct |
| xunit | 2.9.3 | Apache-2.0 | test | direct |
| xunit.abstractions | 2.0.3 | Apache-2.0 (licence URL in the package; no SPDX expression) | test | transitive |
| xunit.analyzers | 1.18.0 | Apache-2.0 | test | transitive |
| xunit.assert | 2.9.3 | Apache-2.0 | test | transitive |
| xunit.core | 2.9.3 | Apache-2.0 | test | transitive |
| xunit.extensibility.core | 2.9.3 | Apache-2.0 | test | transitive |
| xunit.extensibility.execution | 2.9.3 | Apache-2.0 | test | transitive |
| xunit.runner.visualstudio | 2.8.2 | Apache-2.0 | test | direct |
| xunit.runner.visualstudio | 3.1.4 | Apache-2.0 | test | direct |

The PostgreSQL licence used by Npgsql is a permissive licence similar to the MIT and BSD licences.

## .NET runtime

The projects target .NET 10 and ASP.NET Core 10 (MIT, <https://github.com/dotnet/runtime> and
<https://github.com/dotnet/aspnetcore>). The runtime is not part of this repository.
`scripts/publish-demo-bundle.ps1` produces self-contained bundles that do contain the .NET runtime and
the runtime packages above. Anyone who distributes such a bundle must include this file, `LICENSE`,
`NOTICE` and the .NET runtime's own `LICENSE.TXT` and `THIRD-PARTY-NOTICES.TXT`.

## Go modules (Fabric chaincode, `chaincode/fabric`)

Modules compiled into the chaincode or its tests:

| Module | Version | Licence |
|---|---|---|
| github.com/go-openapi/jsonpointer | v0.20.0 | Apache-2.0 |
| github.com/go-openapi/jsonreference | v0.20.2 | Apache-2.0 |
| github.com/go-openapi/spec | v0.20.9 | Apache-2.0 |
| github.com/go-openapi/swag | v0.22.4 | Apache-2.0 |
| github.com/gobuffalo/envy | v1.10.2 | MIT |
| github.com/gobuffalo/packd | v1.0.2 | MIT |
| github.com/gobuffalo/packr | v1.30.1 | MIT |
| github.com/golang/protobuf | v1.5.4 | BSD-3-Clause |
| github.com/hyperledger/fabric-chaincode-go | v0.0.0-20240704073638-9fb89180dc17 | Apache-2.0 |
| github.com/hyperledger/fabric-contract-api-go | v1.2.2 | Apache-2.0 |
| github.com/hyperledger/fabric-protos-go | v0.3.7 | Apache-2.0 |
| github.com/joho/godotenv | v1.5.1 | MIT |
| github.com/josharian/intern | v1.0.0 | MIT |
| github.com/mailru/easyjson | v0.7.7 | MIT |
| github.com/rogpeppe/go-internal | v1.11.0 | BSD-3-Clause |
| github.com/xeipuuv/gojsonpointer | v0.0.0-20190905194746-02993c407bfb | Apache-2.0 |
| github.com/xeipuuv/gojsonreference | v0.0.0-20180127040603-bd5ef7bd5415 | Apache-2.0 |
| github.com/xeipuuv/gojsonschema | v1.2.0 | Apache-2.0 |
| golang.org/x/mod | v0.43.0 | BSD-3-Clause |
| golang.org/x/net | v0.65.0 | BSD-3-Clause |
| golang.org/x/sys | v0.51.0 | BSD-3-Clause |
| golang.org/x/text | v0.45.0 | BSD-3-Clause |
| google.golang.org/genproto/googleapis/rpc | v0.0.0-20261214173527-5f09e1c32006 | Apache-2.0 |
| google.golang.org/grpc | v1.86.0 | Apache-2.0 |
| google.golang.org/protobuf | v1.36.12 | BSD-3-Clause |
| gopkg.in/yaml.v3 | v3.0.1 | MIT AND Apache-2.0 |

`go.sum` and `go.work.sum` also record checksums for modules that appear in the wider module graph but
are not compiled into the chaincode. Some of those (for example modules from HashiCorp) are under
MPL-2.0. They are not built, linked or distributed by this repository.

## Python (independent verifier, `tools/pyverify`)

| Package | Licence | Use |
|---|---|---|
| cryptography (49.0.0 or later for the hybrid profile) | Apache-2.0 OR BSD-3-Clause | runtime |
| pytest | MIT | tests |

These packages are installed by the user and are not included in the repository.

## Container images (local Fabric test network only)

`deploy/local/fabric/compose.yaml` refers to Hyperledger Fabric 2.5.12 images (Apache-2.0). The images
are pulled by the user and are not included in the repository.

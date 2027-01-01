# Executable CLI and service API tutorial

This guide starts with a clean checkout and ends with proofs verified without a running service. It uses only
synthetic P-256 keys, synthetic claims, loopback HTTP and the in-memory or process-internal ScooterCoin simulator.
No real node, database, external network or production credential is involved.

The separate `vdo-dev` executable and its `dev-*` commands are a deliberately small tutorial client. They generate
development keys, sign client-side objects/events and call the v1 API. They are not a production key store or
administration tool. Keeping HTTP out of `vdo` preserves its enforced offline isolation: the existing `trust-entry`
and `verify` commands remain the dependency-free offline tooling. See the [v1 API reference](api.md) for the complete
endpoint and error contract.

## 1. Prerequisites and a clean build

Use Windows with:

- the .NET SDK selected by `global.json`,
- PowerShell 7 (`pwsh`), and
- `curl.exe` on `PATH`.

Run all blocks from the repository root. When a service is running in a second PowerShell window, give that window
the same working directory and `VDO_TUTORIAL_REPO` value. The test gate runs the same blocks in a temporary working
directory and substitutes random loopback ports for 5080 and 5081.

```powershell
# vdo-tutorial: exit=0 contains=Repository:
if (-not $env:VDO_TUTORIAL_REPO) { $env:VDO_TUTORIAL_REPO = (Get-Location).Path }
Write-Output "Repository: $env:VDO_TUTORIAL_REPO"
```

Restore the centrally pinned packages and build everything in Release mode. Warnings are errors.

```powershell
# vdo-tutorial: exit=0 contains=restore
dotnet restore "$env:VDO_TUTORIAL_REPO/Vdo.slnx" --nologo
```

```powershell
# vdo-tutorial: exit=0 contains=succeeded
dotnet build "$env:VDO_TUTORIAL_REPO/Vdo.slnx" --configuration Release --no-restore -warnaserror
```

## 2. Generate synthetic keys and the trust archive

Create an empty tutorial directory. The command refuses to overwrite a non-empty directory. It creates separate
issuer, three owner, two register and exporter keys, plus `trust-archive.json` and a small client session file later.
Private keys are P-256 development material, valid for this synthetic example only; never commit or reuse them.
The trust archive contains public keys and their roles, networks and validity intervals, not private keys.

```powershell
# vdo-tutorial: exit=0 contains=SYNTHETIC_KEYS_CREATED
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.DevCli/bin/Release/net10.0/vdo-dev.dll" dev-init --directory tutorial-work
```

The printed networks are `synthetic-tutorial-memory` and `scootercoin-simnet`. Issuer, owner and exporter entries use
network `*`; each register receipt key is restricted to its exact network. All generated times and claims remain
synthetic. The service receives only its register and exporter private-key paths. Issuer and owner private keys stay
with the CLI client.

## 3. Start the in-memory service

Run this command in a **second PowerShell window** and leave it open. `Development` enables only the synthetic
`X-Vdo-Development-Key` authentication scheme. The explicit URL is loopback-only. Memory is immediately `final` for
this test, is not persistent, and loses all register state when stopped.

```powershell
# vdo-tutorial: service=memory status=200 contains=ok
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.Service/bin/Release/net10.0/Vdo.Service.dll" --Register:Adapter memory --Register:Memory:Network synthetic-tutorial-memory --Register:Memory:PrivateKeyPath tutorial-work/register-memory.private.json --Security:TrustArchivePath tutorial-work/trust-archive.json --Security:ExportPrivateKeyPath tutorial-work/exporter.private.json --urls http://127.0.0.1:5080
```

The marker's expected status and `ok` fragment describe the anonymous `GET /health` readiness check. Stop this
service later with **Ctrl+C** in its own window.

## 4. Issue, transfer and create a competing transfer with the CLI

Issue creates a signed `vdo-object-v1` and issue event 0. The service validates the schemas, hashes, history,
signatures, trust roles, times and exact register binding before the register accepts it. The JSON output includes
the exact request and response bodies. A final memory write returns HTTP 201 and a signed authoritative receipt.

```powershell
# vdo-tutorial: exit=0 contains=ISSUE_ACCEPTED
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.DevCli/bin/Release/net10.0/vdo-dev.dll" dev-issue --directory tutorial-work --service http://127.0.0.1:5080
```

Transfer reads the current head, signs event 1 as `owner-a` to `owner-b`, and sends it with a new idempotency key.
The recipient does not sign this version 1 event.

```powershell
# vdo-tutorial: exit=0 contains=TRANSFER_ACCEPTED
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.DevCli/bin/Release/net10.0/vdo-dev.dll" dev-transfer --directory tutorial-work --service http://127.0.0.1:5080 --actor owner-a --recipient owner-b
```

Now `owner-b` signs two different transfers from the **same** head. The command sends the first and then deliberately
sends the second with that same expected head. The first returns 201. The refusal returns 409 with stable code
`conflicting_transfer`; it appends no second event. The overall demonstration command exits 0 only when that exact
refusal is observed.

```powershell
# vdo-tutorial: exit=0 contains=conflicting_transfer
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.DevCli/bin/Release/net10.0/vdo-dev.dll" dev-compete --directory tutorial-work --service http://127.0.0.1:5080 --actor owner-b --first-recipient owner-a --second-recipient owner-c
```

For a new intentional operation, always reread the head, build and sign a new event, and use a new idempotency key.
Retrying an uncertain HTTP request instead uses the original key and exactly the same logical command.

## 5. Export, verify offline and detect a one-byte edit

Export the active object. The service reads the complete history, checks its head and final receipt, creates a fresh
`proof_id` and `exported_at`, signs `proof_hash` with the exporter key, and verifies its own result before returning it.

```powershell
# vdo-tutorial: exit=0 contains=PROOF_EXPORTED
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.DevCli/bin/Release/net10.0/vdo-dev.dll" dev-export --directory tutorial-work --service http://127.0.0.1:5080 --output memory-active.vdo-proof.json
```

Verify the export against the explicit trust archive. `VALID_AS_EXPORTED` means that the exported object, complete
hash-linked history, signatures, trust policy and receipt were valid at export time. It does **not** mean that the
current register was queried, that business claims are true, or that continued use is approved.

```powershell
# vdo-tutorial: exit=0 contains=VALID_AS_EXPORTED
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.Cli/bin/Release/net10.0/vdo.dll" verify memory-active.vdo-proof.json --trust tutorial-work/trust-archive.json --json
```

Read the receipt from the exported proof rather than reconstructing it from console text:

```powershell
# vdo-tutorial: exit=0 contains=receipt_fields
$proof = Get-Content -Raw memory-active.vdo-proof.json | ConvertFrom-Json
Write-Output "receipt_fields"
$proof.receipts[0] | ConvertTo-Json -Depth 8
```

Each memory receipt field has one job:

| Field | Meaning |
|---|---|
| `track`, `network`, `protocol_version` | The exact register semantics and installation/network binding. Here they are `memory`, `synthetic-tutorial-memory` and `vdo-memory-register-v1`. |
| `object_id`, `event_hash`, `sequence` | The object and exact head event covered by this receipt. Memory exports carry the final head receipt; sequence is 2 after the accepted competing-transfer winner. |
| `role: authoritative` | This is the selected register's acceptance record, not a supplementary hash anchor. |
| `status: final` | The in-process test commit completed. It is not persistence or independent consensus. |
| `observed_at` | The register's timestamp for this observation. It is not a trusted external timestamp authority. |
| `details.register_sequence`, `details.test_only` | Memory-specific observation details and an explicit synthetic-test warning. |
| `receipt_hash` | The canonical hash binding the preceding receipt fields. |
| `receipt_signature` | The register key's signature over that hash; the trust archive must authorise this key as `register` for the exact network and time. |

Now copy the proof and change exactly one ASCII byte: the claim `TUTORIAL-1` becomes `TUTORIAL-2`. The original is
unchanged.

```powershell
# vdo-tutorial: exit=0 contains=TAMPERED_ONE_BYTE
$text = [IO.File]::ReadAllText("memory-active.vdo-proof.json")
$characterIndex = $text.IndexOf("TUTORIAL-1", [StringComparison]::Ordinal) + "TUTORIAL-".Length
if ($characterIndex -lt "TUTORIAL-".Length) { throw "Synthetic claim not found" }
$bytes = [IO.File]::ReadAllBytes("memory-active.vdo-proof.json")
$byteIndex = [Text.Encoding]::UTF8.GetByteCount($text.Substring(0, $characterIndex))
if ($bytes[$byteIndex] -ne [byte]49) { throw "Unexpected claim byte" }
$bytes[$byteIndex] = [byte]50
[IO.File]::WriteAllBytes("memory-tampered.vdo-proof.json", $bytes)
Write-Output "TAMPERED_ONE_BYTE"
```

Verification now fails with exit 11 and `invalid_event`: the issue event's signed `object_hash` no longer matches
the changed embedded object. Other edits can produce different stable codes; none should be interpreted as a partial pass.

```powershell
# vdo-tutorial: exit=11 contains=invalid_event
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.Cli/bin/Release/net10.0/vdo.dll" verify memory-tampered.vdo-proof.json --trust tutorial-work/trust-archive.json --json
```

## 6. Revoke and verify the retained history

The issuer signs a terminal `revoke` from the current head with reason `tutorial_revoked`. Revocation does not delete
the object or history. A later transfer would return 409 `revoked`.

```powershell
# vdo-tutorial: exit=0 contains=REVOCATION_ACCEPTED
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.DevCli/bin/Release/net10.0/vdo-dev.dll" dev-revoke --directory tutorial-work --service http://127.0.0.1:5080
```

```powershell
# vdo-tutorial: exit=0 contains=revoked
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.DevCli/bin/Release/net10.0/vdo-dev.dll" dev-export --directory tutorial-work --service http://127.0.0.1:5080 --output memory-revoked.vdo-proof.json
```

Stop the memory service with **Ctrl+C** in its window. The test gate stops it before this block. Verification still
succeeds, now with `state: revoked` and head sequence 3. The report's `revocation_notice` explicitly says that
historical integrity is not approval for continued use. `current_register_state_checked` remains `false`.

```powershell
# vdo-tutorial: stop=memory exit=0 contains=VALID_AS_EXPORTED
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.Cli/bin/Release/net10.0/vdo.dll" verify memory-revoked.vdo-proof.json --trust tutorial-work/trust-archive.json --json
```

## 7. Repeat the flow as raw HTTP against the ScooterCoin simulator

This section shows the actual HTTP boundary. The CLI only prepares signed request files and reads the current head;
`curl.exe` sends every write and export. The printed request files are the exact JSON bodies, with real hashes and
signatures. The curl output prints each exact response body followed by `HTTP_STATUS:<status>`.

Start this service in a **second PowerShell window** with the same working directory and repository environment value.
The simulator is process-internal, deterministic and non-persistent. `ProduceBlockOnSubmit=true` and required depth 1
make each accepted write final in this local profile. No ScooterCoin node or socket is contacted.

```powershell
# vdo-tutorial: service=scootercoin status=200 contains=ok
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.Service/bin/Release/net10.0/Vdo.Service.dll" --Register:Adapter scootercoin --Register:ScooterCoin:Backend simulator --Register:ScooterCoin:PrivateKeyPath tutorial-work/register-scootercoin.private.json --Register:ScooterCoin:RequiredConfirmationDepth 1 --Register:ScooterCoin:ProduceBlockOnSubmit true --Security:TrustArchivePath tutorial-work/trust-archive.json --Security:ExportPrivateKeyPath tutorial-work/exporter.private.json --urls http://127.0.0.1:5081
```

Inspect the active adapter. The response identifies track `scootercoin`, network `scootercoin-simnet`, protocol
`vdo-scootercoin-transfer-v1`, its confirmation-depth finality rule and `persistent:false`.

```powershell
# vdo-tutorial: kind=http status=200 contains=vdo-scootercoin-transfer-v1
curl.exe --silent --show-error --header "X-Vdo-Development-Key: synthetic-local-development" --write-out "`nHTTP_STATUS:%{http_code}`n" http://127.0.0.1:5081/v1/register
```

Prepare a fresh issue request. `tutorial-work/session.json` records the new object ID for later commands; it contains
no private key. Display the complete signed request body before sending it.

```powershell
# vdo-tutorial: exit=0 contains=REQUEST_PREPARED
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.DevCli/bin/Release/net10.0/vdo-dev.dll" dev-issue --directory tutorial-work --service http://127.0.0.1:5081 --request-out http-issue-request.json --prepare-only
```

```powershell
# vdo-tutorial: exit=0 contains=vdo-object-v1
Get-Content -Raw http-issue-request.json
```

Send the exact file. Required headers are the synthetic development key, a unique idempotency key and UTF-8 JSON.
The 201 response is a `CommitResult`: `status`, `event_hash`, `sequence` and the signed `receipt` explained above.
ScooterCoin receipt details additionally bind the event to simulated transaction/object outputs and block inclusion.

```powershell
# vdo-tutorial: kind=http status=201 contains=final
curl.exe --silent --show-error --request POST --header "X-Vdo-Development-Key: synthetic-local-development" --header "Idempotency-Key: tutorial-issue-001" --header "Content-Type: application/json" --data-binary "@http-issue-request.json" --write-out "`nHTTP_STATUS:%{http_code}`n" http://127.0.0.1:5081/v1/objects
```

Read the stored object, authoritative head and complete history. Their response schemas are respectively
`{object,object_hash}`, `{sequence,event_hash,state,owner,receipt_status}`, and
`{events,next_after_sequence,has_more}`. The object ID comes from the exact prepared request/session, not a copied UUID.

```powershell
# vdo-tutorial: kind=http status=200 contains=object_hash
$objectId = (Get-Content -Raw tutorial-work/session.json | ConvertFrom-Json).object.object_id
curl.exe --silent --show-error --header "X-Vdo-Development-Key: synthetic-local-development" --write-out "`nHTTP_STATUS:%{http_code}`n" "http://127.0.0.1:5081/v1/objects/$objectId"
```

```powershell
# vdo-tutorial: kind=http status=200 contains=receipt_status
$objectId = (Get-Content -Raw tutorial-work/session.json | ConvertFrom-Json).object.object_id
curl.exe --silent --show-error --header "X-Vdo-Development-Key: synthetic-local-development" --write-out "`nHTTP_STATUS:%{http_code}`n" "http://127.0.0.1:5081/v1/objects/$objectId/head"
```

```powershell
# vdo-tutorial: kind=http status=200 contains=next_after_sequence
$objectId = (Get-Content -Raw tutorial-work/session.json | ConvertFrom-Json).object.object_id
curl.exe --silent --show-error --header "X-Vdo-Development-Key: synthetic-local-development" --write-out "`nHTTP_STATUS:%{http_code}`n" "http://127.0.0.1:5081/v1/objects/$objectId/history?after_sequence=-1&limit=100"
```

Prepare and display the exact Alice-to-Bob transfer. Its envelope has `event` and `expected_previous_hash`; the
idempotency key remains a header, never a second body field.

```powershell
# vdo-tutorial: exit=0 contains=REQUEST_PREPARED
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.DevCli/bin/Release/net10.0/vdo-dev.dll" dev-transfer --directory tutorial-work --service http://127.0.0.1:5081 --actor owner-a --recipient owner-b --request-out http-transfer-request.json --prepare-only
```

```powershell
# vdo-tutorial: exit=0 contains=expected_previous_hash
Get-Content -Raw http-transfer-request.json
```

```powershell
# vdo-tutorial: kind=http status=201 contains=final
$objectId = (Get-Content -Raw tutorial-work/session.json | ConvertFrom-Json).object.object_id
curl.exe --silent --show-error --request POST --header "X-Vdo-Development-Key: synthetic-local-development" --header "Idempotency-Key: tutorial-transfer-001" --header "Content-Type: application/json" --data-binary "@http-transfer-request.json" --write-out "`nHTTP_STATUS:%{http_code}`n" "http://127.0.0.1:5081/v1/objects/$objectId/transfers"
```

Prepare two transfers signed by Bob from one head and display both exact bodies. Send A first, then B. A returns a
full final `CommitResult`; B returns RFC 9457 `application/problem+json` with `status:409`, stable
`code:"conflicting_transfer"` and safe current-head details. B creates no event.

```powershell
# vdo-tutorial: exit=0 contains=first_request_file
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.DevCli/bin/Release/net10.0/vdo-dev.dll" dev-compete --directory tutorial-work --service http://127.0.0.1:5081 --actor owner-b --first-recipient owner-a --second-recipient owner-c --request-out-prefix http-compete --prepare-only
```

```powershell
# vdo-tutorial: exit=0 contains=expected_previous_hash
Get-Content -Raw http-compete-a.json
Get-Content -Raw http-compete-b.json
```

```powershell
# vdo-tutorial: kind=http status=201 contains=final
$objectId = (Get-Content -Raw tutorial-work/session.json | ConvertFrom-Json).object.object_id
curl.exe --silent --show-error --request POST --header "X-Vdo-Development-Key: synthetic-local-development" --header "Idempotency-Key: tutorial-compete-a" --header "Content-Type: application/json" --data-binary "@http-compete-a.json" --write-out "`nHTTP_STATUS:%{http_code}`n" "http://127.0.0.1:5081/v1/objects/$objectId/transfers"
```

```powershell
# vdo-tutorial: kind=http status=409 contains=conflicting_transfer
$objectId = (Get-Content -Raw tutorial-work/session.json | ConvertFrom-Json).object.object_id
curl.exe --silent --show-error --request POST --header "X-Vdo-Development-Key: synthetic-local-development" --header "Idempotency-Key: tutorial-compete-b" --header "Content-Type: application/json" --data-binary "@http-compete-b.json" --write-out "`nHTTP_STATUS:%{http_code}`n" "http://127.0.0.1:5081/v1/objects/$objectId/transfers"
```

Export with GET. The complete `vdo-proof-v1` response body is saved and then displayed. For this profile, `receipts`
contains an authoritative receipt for every history event in order. Each transfer's object output spends the previous
object output; the offline CLI checks those links, transaction commitments, block-header hashes and Merkle branches.

```powershell
# vdo-tutorial: kind=http status=200 contains=vdo-proof-v1
$objectId = (Get-Content -Raw tutorial-work/session.json | ConvertFrom-Json).object.object_id
curl.exe --silent --show-error --header "X-Vdo-Development-Key: synthetic-local-development" --output scooter-active.vdo-proof.json --write-out "HTTP_STATUS:%{http_code}`n" "http://127.0.0.1:5081/v1/objects/$objectId/proof"
Get-Content -Raw scooter-active.vdo-proof.json
```

The JSON verifier report has `anchor_checks`. For every receipt, `commitment_matches:true` confirms the event/output
commitment; `inclusion_path_valid:true` and `header_hash_valid:true` confirm the exported inclusion material;
`previous_output_link_valid:true` on transfers confirms the object-output chain. `depth_declared` records observed
and required depth. `current_best_chain_checked:false` is intentional: an offline file cannot measure today's chain.

```powershell
# vdo-tutorial: exit=0 contains=VALID_AS_EXPORTED
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.Cli/bin/Release/net10.0/vdo.dll" verify scooter-active.vdo-proof.json --trust tutorial-work/trust-archive.json --json
```

Repeat the one-byte tamper against this independent export and observe the same stable rejection.

```powershell
# vdo-tutorial: exit=0 contains=TAMPERED_ONE_BYTE
$text = [IO.File]::ReadAllText("scooter-active.vdo-proof.json")
$characterIndex = $text.IndexOf("TUTORIAL-1", [StringComparison]::Ordinal) + "TUTORIAL-".Length
if ($characterIndex -lt "TUTORIAL-".Length) { throw "Synthetic claim not found" }
$bytes = [IO.File]::ReadAllBytes("scooter-active.vdo-proof.json")
$byteIndex = [Text.Encoding]::UTF8.GetByteCount($text.Substring(0, $characterIndex))
if ($bytes[$byteIndex] -ne [byte]49) { throw "Unexpected claim byte" }
$bytes[$byteIndex] = [byte]50
[IO.File]::WriteAllBytes("scooter-tampered.vdo-proof.json", $bytes)
Write-Output "TAMPERED_ONE_BYTE"
```

```powershell
# vdo-tutorial: exit=11 contains=invalid_event
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.Cli/bin/Release/net10.0/vdo.dll" verify scooter-tampered.vdo-proof.json --trust tutorial-work/trust-archive.json --json
```

Prepare, display and POST the issuer's signed revocation. The 201 response has the same `CommitResult` schema at the
new head. Revocation retains the complete history and all earlier receipts.

```powershell
# vdo-tutorial: exit=0 contains=REQUEST_PREPARED
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.DevCli/bin/Release/net10.0/vdo-dev.dll" dev-revoke --directory tutorial-work --service http://127.0.0.1:5081 --request-out http-revoke-request.json --prepare-only
```

```powershell
# vdo-tutorial: exit=0 contains=tutorial_revoked
Get-Content -Raw http-revoke-request.json
```

```powershell
# vdo-tutorial: kind=http status=201 contains=final
$objectId = (Get-Content -Raw tutorial-work/session.json | ConvertFrom-Json).object.object_id
curl.exe --silent --show-error --request POST --header "X-Vdo-Development-Key: synthetic-local-development" --header "Idempotency-Key: tutorial-revoke-001" --header "Content-Type: application/json" --data-binary "@http-revoke-request.json" --write-out "`nHTTP_STATUS:%{http_code}`n" "http://127.0.0.1:5081/v1/objects/$objectId/revocations"
```

Export the revoked proof and print its exact body. Its `head.state` is `revoked`; that is retained historical state,
not a new online revocation-list query.

```powershell
# vdo-tutorial: kind=http status=200 contains=revoked
$objectId = (Get-Content -Raw tutorial-work/session.json | ConvertFrom-Json).object.object_id
curl.exe --silent --show-error --header "X-Vdo-Development-Key: synthetic-local-development" --output scooter-revoked.vdo-proof.json --write-out "HTTP_STATUS:%{http_code}`n" "http://127.0.0.1:5081/v1/objects/$objectId/proof"
Get-Content -Raw scooter-revoked.vdo-proof.json
```

Stop the ScooterCoin service with **Ctrl+C**. The final check needs neither the service nor the simulator. It still
returns `VALID_AS_EXPORTED`, with `current_register_state_checked:false` and `current_best_chain_checked:false`.

```powershell
# vdo-tutorial: stop=scootercoin exit=0 contains=VALID_AS_EXPORTED
dotnet "$env:VDO_TUTORIAL_REPO/src/Vdo.Cli/bin/Release/net10.0/vdo.dll" verify scooter-revoked.vdo-proof.json --trust tutorial-work/trust-archive.json --json
```

## 8. Troubleshooting and stable codes

CLI failures print JSON when `--json` is used (and for every `dev-*` command). API errors use
`application/problem+json` with `type`, `title`, `status`, stable `code` and optional safe `details`. The table lists
all stable CLI verification codes and all v1 API codes reachable in these local profiles. A `dev-*` HTTP refusal uses
the API's code; codes without a dedicated verifier exit mapping use exit 70.

| Stable code | CLI exit | HTTP status | Cause and fix |
|---|---:|---:|---|
| `invalid_arguments` | 2 | not used by v1 | A CLI command/option/path option is missing, duplicated or invalid. Use the exact options above. The dev client also rejects non-loopback or non-HTTP service URLs. |
| `input_unavailable` | 3 | not returned | A proof, trust, payload, MSP or session/key file is missing or unreadable. Check the working directory and path; do not regenerate a different trust archive for an old proof. |
| `input_too_large` | 4 | not returned | A CLI JSON input exceeds its format limit. Keep the original bounded proof/archive; do not raise limits for untrusted input. |
| `invalid_object` | 10 | 400, 413 or 422 | Object/request schema, canonical UUID, hashes, register binding or signed object content is invalid. Restore the original bytes or prepare a fresh correctly bound object. A 413 means the configured body limit was exceeded. |
| `invalid_event` | 11 | 400, 413 or 422 | Event/envelope, operation, sequence, head linkage, history pagination or signed event data is invalid. Reread the head and create a new signed event; never edit an old one. |
| `invalid_signature` | 12 | 422 | A signature, key role/network/time or trust binding failed. Use the original generated keys and the complete matching trust archive. |
| `not_final` | 13 | 409 | No final authoritative head receipt is available. Wait for the configured finality and export again; do not treat pending/reorged as final. |
| `unsupported_version` | 14 | 422 | The object/proof/receipt/protocol version is unknown. Use a verifier that supports that version; do not relabel the version. |
| `unsupported_algorithm` | 15 | 422 | The hash or signature suite is unsupported. Generate a supported synthetic P-256 suite with `dev-init`. |
| `wrong_owner` | 16 | 422 | A transfer actor is not the current owner. Reread head/owner and sign with that owner's key. |
| `revoked` | 17 | 409 | The object is terminally revoked. Do not transfer it again; export and inspect the retained history instead. |
| `stale_head` | 18 | 409 | A non-transfer operation expected an old head. Reread, rebuild and re-sign with a new idempotency key. |
| `conflicting_transfer` | 19 | 409 | Another transfer already won from the expected head. Keep the winner; deliberately create a new transfer only from the new head. |
| `payload_mismatch` | 20 | not returned | Optional external payload bytes/size do not match the signed binding. Select the exact original payload file. |
| `invalid_anchor_commitment` | 21 | not returned | A ScooterCoin transaction does not commit to the stated event/recipient. Keep the original receipt and transaction; export again from trusted state. |
| `receipt_event_mismatch` | 22 | not returned | ScooterCoin receipts are missing, duplicated, misordered or bound to another object/event/sequence. Export the complete untouched receipt chain again. |
| `invalid_anchor_inclusion` | 23 | not returned | The Merkle branch does not prove inclusion under the declared block header. Do not edit the branch; obtain a fresh export. |
| `invalid_anchor_header` | 24 | not returned | The raw block-header hash or height disagrees with the receipt. Obtain consistent original inclusion material. |
| `malformed_anchor_receipt` | 25 | not returned | ScooterCoin adapter fields are malformed or incomplete. Use a fresh complete export rather than filling fields manually. |
| `policy_denied` | 27 | 401 or 403 | The development header is missing/wrong (401), or configured register/MSP policy denied the operation (403). Use the synthetic header locally; never weaken policy to make a proof pass. |
| `already_exists` | 70 | 409 | The object or event already exists. Read the existing object instead of forcing a duplicate; use a fresh object for a new example. |
| `idempotency_conflict` | 70 | 409 | An idempotency key was reused for a different logical command. Retry the same command with the same key, or choose a new key for a new command. |
| `not_found` | 70 | 404 | The object or requested register record does not exist. Check the exact lowercase UUID and whether the non-persistent service was restarted. |
| `unsupported_media_type` | 70 | 415 | A write lacked `Content-Type: application/json` or used a non-UTF-8 charset. Send the exact header shown above. |
| `register_unavailable` | 70 | 503 | The configured register is unavailable, or the dev client cannot reach loopback HTTP. Confirm the service window, port and adapter; do not switch to an external endpoint. |
| `internal` | 70 | 408 or 500 | A request timed out (408) or an unexpected safe failure occurred (500). Retry bounded idempotent requests with the same key; inspect local logs without exposing key material. |

For `verify`, a proof path or path-option value beginning with `--` must be written with a path prefix, for example
`./--proof.json`. Otherwise the token is parsed as an option and the command returns `invalid_arguments` (exit 2).

Common service-start failures are also stable and fail before HTTP starts:

| Startup code | Cause and fix |
|---|---|
| `VDO_CONFIG_KEY_PATH_REQUIRED` | A required trust/export/register key path was omitted without `--dev-keys`. Add the exact tutorial paths. |
| `VDO_CONFIG_FILE_UNAVAILABLE` | A configured key/trust file cannot be read. Check the shared working directory and path. |
| `VDO_CONFIG_FILE_INVALID` | A configured file is empty or exceeds its limit. Use the original generated file. |
| `VDO_CONFIG_PRIVATE_KEY_INVALID` | Private-key schema or material is inconsistent. Regenerate a new synthetic tutorial directory; never hand-edit key JSON. |
| `VDO_CONFIG_EXPORT_KEY_UNTRUSTED` | The exporter key is absent from the archive with role `exporter`. Use matching files from one `dev-init`. |
| `VDO_CONFIG_REGISTER_KEY_UNTRUSTED` | The register key is absent with role `register`. Use the memory key for memory and the ScooterCoin key for the simulator. |
| `VDO_CONFIG_REGISTER_ADAPTER_UNKNOWN` | `Register:Adapter` is not exactly `memory`, `postgresql`, `fabric` or `scootercoin`. This tutorial uses only `memory` and `scootercoin`. |
| `VDO_CONFIG_MEMORY_NETWORK_REQUIRED` | The configured memory network is empty. Restore `synthetic-tutorial-memory`. |
| `VDO_CONFIG_DEV_AUTH_PRODUCTION` | The synthetic development authentication scheme was requested in Production. Use the Development tutorial profile only; production authentication is a separate design. |
| `VDO_CONFIG_HTTP_LIMIT_INVALID` | An HTTP body/depth/string/collection/timeout setting is outside its allowed range. Remove the override to use the documented defaults. |
| `VDO_CONFIG_SCOOTERCOIN_BACKEND_UNKNOWN` | The backend is not exactly `simulator` or `rpc`. Use `simulator` here; no real node is part of this guide. |
| `VDO_CONFIG_SCOOTERCOIN_OPTION_INVALID` | A simulator depth/block/time option is invalid. Restore depth 1, `ProduceBlockOnSubmit=true` and the default initial block time. |

## 9. What has and has not been proven

You have now exercised both the CLI and raw v1 HTTP flow through issue, transfer, a refused competing transfer,
export, offline verification, one-byte tamper detection and revocation on two local adapters. Memory proves only its
in-process reference behavior. The ScooterCoin simulator additionally exercises exported object-output and inclusion
checks; it does not prove real-node consensus, current best-chain membership, persistence, production authentication,
current ownership, business-claim truth or approval to use a revoked object.

For exact per-endpoint schemas and status/error matrices, continue to the [v1 API reference](api.md). For broader
adapter guarantees, see the [overview](overview.md) and [ScooterCoin guide](scootercoin.md).

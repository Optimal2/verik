# Local demo walkthrough

The demo starts the real `Vdo.Service` on a random loopback port and serves its browser UI on another loopback
address. The demo host creates and signs real objects and events with synthetic P-256 keys, calls the real v1 API,
and runs the real `Vdo.Cli` verifier in process. JavaScript performs no cryptographic or register verification.
Private keys never go to the browser.

All identities and certificates are synthetic. The default memory register needs no database and is immediately
`final`, but it is neither persistent nor a production guarantee.

## Start the English demo

From the repository root, using the .NET 10 SDK pinned by `global.json`, run exactly:

```powershell
dotnet run --project src/Vdo.Demo/Vdo.Demo.csproj --configuration Release
```

Open:

```text
http://127.0.0.1:5090/?lang=en
```

Stop the demo host with **Ctrl+C**. The optional **EN | SV** buttons change all visible text without reloading or
losing the session. `?lang=en` takes precedence over the saved browser choice; without it, the saved choice and
then browser language preference are used.

## Guided SQL batch anchoring flow

Open this exact flow at:

```text
http://127.0.0.1:5090/?lang=en#sql-anchoring
```

It is available on the same page in the repository demo and in the self-contained bundle. **This flow does not run
PostgreSQL.** Its ordered SQL event store is an explicit in-memory PostgreSQL simulation, and its ScooterCoin-style
chain is the existing in-process simulator: **simulated chain, not a real network**. No server, node, Docker container,
external endpoint or CDN resource is needed. The normal **Reset the demo** button also clears this flow.

The general adapter walkthrough below shows authoritative register receipts and, for ScooterCoin, event anchors. The
SQL flow adds the parts that those views do not show: global event order, one batch Merkle root, the anchor transaction
that commits that root, per-event batch branches, and an offline proof result covering both Merkle levels. It uses the
production `PostgreSqlAnchorMerkle` and `ScooterCoinBatchAnchor` implementations and the real `Vdo.Cli` verifier; only
the SQL storage and chain are simulated.

| SQL step | Control | Visible result and its limit |
|---|---|---|
| 1 | **Create the SQL demo object** | Creates and signs a synthetic `vdo-object-v1` and its issue event. The readback shows global register sequence 1, object event sequence 0 and the event hash. This is signed input to the simulated SQL log, not evidence of a real database write. |
| 2 | **Append the transfer event** | Alice signs a hash-linked transfer to Bob. The log retains issue plus transfer at global sequences 1 and 2, fixing their order for one batch. |
| 3 | **Anchor the two-event batch** | Shows the batch ID, global range, event count, double-SHA-256 Merkle root, one simulated anchor transaction ID, output index, block hash/height and observed depth. The per-event receipt view shows each batch Merkle branch. A simulated final observation is not real-node consensus, permanent finality or current best-chain membership. |
| 4 | **Export and verify the anchored proof** | Exports `vdo-proof-v1` with the final authoritative SQL receipt and one `vdo-postgresql-scootercoin-anchor-v1` receipt per event. The real CLI checks the history, signatures, explicit trust archive, event-to-batch branches, transaction commitment, transaction-to-block branches and block header. Observe `VALID_AS_EXPORTED`, two anchor checks and the notice that current SQL and best-chain state were not checked. |
| 4 | **Download anchored proof** / **Download trust archive** | Downloads the exact verified proof and its explicit public trust archive for local comparison or CLI verification. Downloading alone adds no guarantee. |
| 5 | **Alter the stored event and verify** | Changes only the in-memory transfer recipient from Bob to Carol without repairing its signed event hash. The readback marks the hash mismatch; the separate exported copy receives `INVALID`, stable code `invalid_event` and verifier exit code 11. The result links directly to [threat-model row T02](threat-model.md#t02). This demonstrates detection of recipient replacement, not prevention of database writes. |
| 5 | **Download rejected proof** / **Verify the untouched original** | Downloads the rejected copy for comparison. Rechecking the untouched original returns `VALID_AS_EXPORTED`, proving that the tamper action did not rewrite it. |

**Show technical details** in the SQL section exposes the action result and complete readback state, including batch
receipts. The [SQL anchoring guide](sql-anchoring.md) describes the production component, its persistence and recovery;
those database behaviours are not claimed by this no-setup UI simulation.

## Give a colleague a self-contained bundle

PowerShell 7 and the repository's .NET SDK are needed only on the build machine. Build unsigned, self-contained
bundles for Windows x64, macOS Arm64, macOS x64 and Linux x64 with:

```powershell
pwsh -NoProfile -File scripts/publish-demo-bundle.ps1
```

Select one or more platforms with `-Runtime`, for example `-Runtime win-x64` or
`-Runtime osx-arm64,osx-x64`. The script writes `artifacts/demo-bundle/<rid>/`, one
`verik-demo-<rid>.zip` per selected platform and a corresponding `.zip.sha256` file. The output directory and all
binaries are git-ignored. Zip entries have a deterministic sorted file list and fixed metadata timestamps;
`START-HERE.txt` identifies the source commit but has no build timestamp.

Each folder contains the demo, the `vdo` offline verifier, the available English guides, a synthetic exported proof
and its public trust archive. The publish step creates that sample through the real demo's HTTP
issue→transfer→export flow and verifies it with the published CLI. A hygiene scan fails if a binary or text file
contains the build machine's repository path, user-profile path, user name or machine name. Debug symbols are not
included, so source build paths are not carried in PDB files.

Give the colleague the zip and its SHA-256 file. After extraction, the recipient needs neither the repository, the
.NET SDK nor network access. `START-HERE.txt` has the exact platform command, the English loopback URL, the stop
command and a one-line offline verification command with `--lang en` for English labels and descriptions. On macOS it
also explains that the bundle is unsigned and not notarised, how to make the executables runnable and how to clear the
quarantine attribute on this local build.
The demo stores generated working data under per-user app-data (with a per-user temp fallback), never in the bundle,
and removes its session directory on a normal exit.

The `DemoBundleTests` test publishes only the current platform, starts the published demo on an ephemeral loopback
port, exercises state plus issue→transfer→export over HTTP, verifies both that export and the included sample with
the published CLI, extracts the zip for the run test, and checks that the bundle remains unchanged and passes the
hygiene scan. It takes about 20–25 seconds in isolation on the measured Windows build machine, but publishing can
exceed 60 seconds when the full test assemblies run in parallel. It is therefore opt-in through the
`KraverDemoBundle=true` trait. Enable it in the local gate with `-MedDemoBundle`, or run only this test:

```powershell
dotnet test tests/Vdo.Demo.Tests/Vdo.Demo.Tests.csproj --configuration Release --filter KraverDemoBundle=true
```

Building another platform's executable is not a run test of that platform. Run the same opt-in bundle test on macOS
Arm64, macOS x64 or Linux x64 to make that platform's runtime claim.

Use **Choose the register adapter** in the page to select **Memory**, **ScooterCoin (simulator)** or **Fabric
(simulator)**. Changing the choice stops the embedded service, discards the synthetic session and starts a new real
service on the selected adapter. New identities, keys and object IDs are generated; there is no browser mock path.
PostgreSQL is disabled unless a local connection string is explicitly configured on the demo host, as documented in
the [Swedish demo guide](../drift/demonstration.md). Its disabled option shows that reason.

The initial adapter can also be selected at startup, for example:

```powershell
dotnet run --project src/Vdo.Demo/Vdo.Demo.csproj --configuration Release -- --register scootercoin
```

Both chain choices are process-internal simulators. They do not start or contact a node, Docker container or external
endpoint.

## Step-by-step: every button and what it proves

Buttons become available when their prerequisites exist. Open **Show technical details** in a step to inspect the
actual HTTP request/response or verifier result; that disclosure is evidence for inspection, not a separate proof.

| Step | Control | What happens and what it proves |
|---|---|---|
| Before starting | **EN** / **SV** | Changes the UI language and accessibility announcements while preserving the session, timeline, technical JSON and results. Stable codes, hashes and JSON are not translated. This proves localisation behaviour only. |
| At any point | **Reset the demo** | Stops the embedded service, removes the session's temporary keys and starts a new synthetic session with new keys. Memory and simulator registers become empty; PostgreSQL data is retained and subsequent issuance creates new objects. Download any proof you need first. |
| Before starting | **Choose the register adapter** | Restarts the real embedded service on Memory, ScooterCoin simulator or Fabric simulator and creates a fresh synthetic session. PostgreSQL can be selected only when the host has an explicit local connection string. |
| Before step 1 | Read **Active register** | Shows the actual `GET /v1/register` response after the latest adapter selection: adapter, track, network, protocol, finality rule and persistence. |
| 1 | **Issue synthetic certificate** | The demo host signs a `vdo-object-v1` containing `course: DEMO-1` and issue event 0, then posts it to `POST /v1/objects`. The real service and register check the format, hashes, signatures, trust roles and register binding. The UI rereads the stored object, head and history. Observe the object ID, issuer, register and sequence 0. |
| 1 | **Show technical details** | Shows the signed issue request and the register's `CommitResult`, including its receipt. With memory, `final` is still only a test result. |
| 2 | **Transfer to Bob** | Alice signs a transfer from the current head. The demo then deliberately tries another transfer signed by Alice from the new head. Observe issue plus transfer in the timeline, Bob as current holder and the old-holder refusal `wrong_owner`. This proves actor/head enforcement and retained history in the selected register. |
| 2 | **Show technical details** | Shows both transfer calls: the accepted Alice-to-Bob transfer and the rejected old-holder attempt. |
| 3 | **Export and verify** | Calls the service's proof endpoint, stores its signed `vdo-proof-v1`, and runs the real offline verifier against that file and the session's local trust archive. Observe `VALID_AS_EXPORTED`, export time, head and the notice that current register state was not checked. |
| 3 | **Download original proof** | Downloads the exact exported JSON as `original.vdo-proof.json`. Downloading adds no verification guarantee by itself. |
| 3 | **Stop the service and verify again** | Stops the real embedded HTTP service before invoking the verifier on the same original and trust archive. The same `VALID_AS_EXPORTED` result now demonstrates verification without the service. Online actions remain refused until reset; this does not claim that current register state was checked. |
| 3 | **Show technical details** | Shows the export exchange and verifier response. After the stop-and-verify action it also exposes the verifier exit code and `service_running: false`. |
| 4 | **Verify tampered copy** | Clones the exported bytes and changes exactly one byte: `DEMO-1` becomes `DEMO-2`. The original is not rewritten. Observe red `INVALID`, the stable verifier error and non-zero exit code. This proves that this specific signed-content edit is detected. |
| 4 | **Download tampered copy** | Downloads the separate `tampered.vdo-proof.json` after the tamper check, allowing the two files to be compared locally. |
| 4 | **Verify untouched original** | Verifies the original again without stopping or restarting the service. Observe `VALID_AS_EXPORTED`: the failed copy did not modify the original. |
| 4 | **Show technical details** | Shows the verifier request, result and exit code for the tampered or original check most recently run in this step. |
| 5 | **Start the competition test** | Bob signs two different transfers from the same head, to Alice and Carol, and the demo sends both concurrently to the real service. Exactly one returns 201; the loser returns `conflicting_transfer` and appends no event. The reread history contains only the winner and has one current holder. If the service was stopped, the demo visibly resets and repeats issuance and Alice-to-Bob first. |
| 5 | **Show technical details** | Shows both concurrent requests and responses, plus the preparation calls if a new session was required. Recipient order in the display is fixed; the winner is determined by the actual responses. |
| Supplement | **Revoke the object** | The issuer signs `revoke` with reason code `demo_revoked`. A subsequent transfer is refused with `revoked`; the demo exports the retained revoked history and verifies it. Observe `state: revoked` and the explicit warning that historical integrity is not approval for continued use. |
| Supplement | **Show technical details** | Shows the revocation, rejected later transfer and new export, together with the verifier result. |

The **Event timeline from the register** and **Synthetic identities** sections are readback views, not extra data
stores in the browser. The timeline retains prior events and marks the register's single head. The identity list
contains public key references only.

## Receipt panel and adapter guarantees

After issuance, **Current object's register receipt** shows fields from the real signed receipt rather than values
constructed in JavaScript. **Show raw receipt JSON** exposes the complete receipt. Memory is identified as a signed
in-process test receipt. Fabric shows the transaction id, `VALID` validation code, block number and endorsing
organisations. PostgreSQL, when explicitly configured, shows the serializable isolation declaration. ScooterCoin's
additional fields are described below.

The adjacent **What this adapter proves — and does not prove** columns use the same wording as the adapter table in
[the English overview](overview.md). A demo test compares every row with the English dictionary so the two
presentations cannot silently diverge.

## When the ScooterCoin simulator is selected

The demo configures a required confirmation depth of two and does not automatically mine submitted transactions.
After issuance the real receipt is `pending` at depth zero. **Mine a block** includes its transaction: the receipt now
has a transaction id, block height/hash and one observed confirmation, but is still `pending`. Mine once more to reach
the configured depth and become `final`. The panel also shows the Merkle branch length.

Once the anchor is in a block, **Reorganise the tip** replaces enough simulator blocks to orphan that anchor. Its
transaction returns to the mempool, the inclusion fields disappear and the receipt returns to `pending`. Mine two new
blocks to watch the same transaction become included and `final` again on the replacement branch. These controls exist
only for the ScooterCoin simulator and call the real in-process chain used by the embedded service.

Keep three ideas separate:

- a **hash receipt** binds a hash commitment to a simulated block at an observed depth;
- the **authoritative register** determines the object's one head under its adapter rules;
- a **client-validated transfer** additionally requires signatures, event history and object-output spending links.

The active simulator track uses the client-validated transfer protocol. A plain hash anchor is not presented as its
replacement. Neither the panel nor `VALID_AS_EXPORTED` proves current best-chain membership, main-net behaviour,
certificate truth or approval to use a revoked object. See [ScooterCoin anchoring and measured results](scootercoin.md)
for the real-node limits and reorganisation measurements.

For the underlying concepts and adapter guarantees, return to the [English overview](overview.md).

---
title: "Local demonstration with the real service P10 — English script"
date: 2026-12-08
status: "Implemented against Vdo.Service and Vdo.Cli"
---

# Five-minute demo in English

[Den svenska demonstrationsguiden](demonstration.md) contains the complete operating instructions, adapter options,
limitations and verification commands. This is the corresponding English presentation script.

## Start and choose a language

From the repository root, with the pinned .NET 10 SDK:

```powershell
dotnet run --project src/Vdo.Demo/Vdo.Demo.csproj --configuration Release
```

Open `http://127.0.0.1:5090`. The keyboard-accessible **EN | SV** switch in the header changes every visible string
without reloading the page or losing the session, timeline, technical JSON or results. A valid `?lang=en` or
`?lang=sv` query parameter takes precedence over the saved choice. Otherwise the last choice in `localStorage` is
used. With no saved choice, Swedish is selected when the browser's preferred languages include Swedish; otherwise
English is selected. The choice persists. Stable codes, identifiers, hashes, JSON and the synthetic identity names
remain untranslated.

All identities are synthetic: **Utfärdare Demo AB**, **Alice**, **Bob** and **Carol**. The objects, P-256 signatures,
selected local register adapter and offline verifier are real implementations. No main net, public test chain,
exchange, explorer or staking service is contacted.

## Presentation script

Load the page and first point to the adapter selector and persistent status rail. Changing **Memory**, **ScooterCoin
(simulator)** or **Fabric (simulator)** restarts the real embedded service with a completely fresh synthetic session;
there is no browser mock. PostgreSQL remains disabled unless the host has an explicit local connection string. Explain
that the status rail shows the adapter the restarted service actually selected.

| Time | Click | Observe and say |
|---|---|---|
| 0:00–0:40 | **Issue synthetic certificate** | “Utfärdare Demo AB and Alice are synthetic, but the object, P-256 signature and register are real implementations.” Show the object ID, issuer, register and sequence 0. Open **Show technical details** for the signed `POST /v1/objects` call and `CommitResult`. |
| 0:40–1:20 | **Transfer to Bob** | “Alice signs from the head. The history is append-only.” Show both issue and transfer, Bob as current holder, and Alice's new attempt being refused with `wrong_owner`. |
| 1:20–2:20 | **Export and verify**, then **Download original proof** | “This is a signed `vdo-proof-v1` from the service.” Show P06's `VALID_AS_EXPORTED`, the export time and the mandatory notice that the current register state has not been checked. “Valid as exported” does not mean “currently valid”. |
| 2:20–3:00 | **Stop the service and verify again** | “The real HTTP service is now stopped. The same file and the same local trust archive produce the same historical result without a service call.” Online actions are refused until a new session is selected. |
| 3:00–3:50 | **Verify tampered copy** | “Only DEMO-1 to DEMO-2 changed in the copy.” Show the red `INVALID`, stable error code and P06's non-zero exit code in the technical view. Click **Verify untouched original** and optionally download both files: the original is unchanged and still `VALID_AS_EXPORTED`. |
| 3:50–4:35 | **Start the competition test** | If the service is stopped, the demo first creates a new session and repeats steps 1–2 through real calls. “Bob signs to Alice and Carol from the same head. Exactly one wins.” Show `conflicting_transfer`, only the winner in the history and one current holder. |
| 4:35–5:00 | **Revoke the object** | “The issuer can end the history but cannot erase it.” Show that a later transfer returns `revoked`, that the new export has `state: revoked`, and that P06 explicitly says historical integrity is not approval for continued use. |

The receipt panel always shows the current object's real signed receipt, with raw JSON behind a toggle. Memory is
identified as an in-process test receipt; Fabric shows `VALID`, the block number and endorsing organisations. The
side-by-side guarantees use the same English wording as the adapter table in `docs/en/overview.md`, kept in sync by a
test.

If the ScooterCoin simulator is active, issuance starts at `pending`, depth zero. Click **Mine a block** once to show
inclusion at depth one of two, then again for `final`. Click **Reorganise the tip** to orphan the anchor, return its
transaction to the mempool and show `pending` again. Two newly mined blocks make it final on the replacement branch.
Use the receipt's actual block and depth values to explain the three different concepts:

- a **hash receipt** shows that a hash commitment is included in a simulated block at an observed depth;
- the **authoritative register** determines the object's single head under its adapter rule;
- a **client-validated transfer** requires checking signatures, history and object outputs, not just a block.

A block or hash receipt alone therefore proves neither ownership nor the certificate's truthfulness, and is not an
authoritative approval. In the active ScooterCoin track, the client-validated transfer protocol is used; a plain
anchor is not presented as a substitute.

## Reset and stop

**Reset the demo** stops the embedded service, clears the session view and starts a new synthetic session with new
keys. Memory and simulator receive empty registers. PostgreSQL retains all data; the next issuance creates new
objects. Download any proof that must be retained before resetting.

The service stop in step 3 is intentional and lasts until reset. Offline verification still works. A historically
valid proof with `state: revoked` does not approve continued use, and `VALID_AS_EXPORTED` never claims that the
current register state was checked.

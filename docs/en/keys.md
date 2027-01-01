# Key rotation and compromise

## What is guaranteed

Rotation does not rewrite a `vdo-object-v1`, its history, receipts or a `vdo-proof-v1`. Offline verification applies
trust policy at each signed item's own declared time, never at the verifier's wall-clock time:

- Validity is `[valid_from, valid_to)`: inclusive start, exclusive end.
- A mathematically valid signature is rejected outside that interval.
- In `vdo-trust-archive-v2`, `compromised_from` records time `T`. The key is rejected for events **at and after** `T`,
  but not before `T`, provided the ordinary validity interval also contains the event time.
- A later compromise therefore does not retroactively invalidate pre-`T` history. `VALID_AS_EXPORTED` remains a
  historical statement, not a statement about current safety or register state.

Trust archive v1 has no compromise field and retains its original semantics. Every v2 key entry has the required,
nullable `compromised_from` field. A v1 archive is never silently interpreted as v2. Object, event, receipt and proof
formats are unchanged. The archive's integer `version` is its replacement counter, not the `v1`/`v2` format name.

## Create a trust entry offline

`trust-entry` derives an entry from explicit public material. It does not read or generate a private key and performs
no network operation:

```text
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- trust-entry --public-key <base64url-public-key> --suite ed25519 --role issuer --network <installation-id> --valid-from 2027-01-01T00:00:00.000Z --valid-to 2028-01-01T00:00:00.000Z --lang en > new-entry.json
```

The command derives `key_id` from SHA-256 of the raw public key bytes. Roles are `issuer`, `owner`, `register` and
`exporter`. Authenticate the key and validity period independently before merging the entry. Add
`"compromised_from": null` when constructing a v2 archive.

When updating an archive:

1. Retain every old key needed by the complete history. Duplicate `key_id` values are rejected.
2. Check the exact suite, public key, role and network. Owner transfers require `owner`, issue/revoke `issuer`,
   receipts `register`, and proof signatures `exporter`.
3. Overlapping validity intervals are supported. A gap is representable, but an event inside it is rejected.
4. If `successor` is used, that key must exist in the same archive with the same role/network and a `valid_from`
   exactly equal to the predecessor's `valid_to`. Cycles are rejected.
5. Advance `version` by exactly one for controlled replacement. The in-process store rejects replay, rollback and
   version gaps. Separate CLI invocations have no persistent rollback database; `--trust` selects the file each time.

## Rotation by role

### Issuer

The object's `issuer` and issue event continue to use the old key. Add the new `issuer` key and set the old entry's
`successor` to its `key_id`. A later revoke may then name the new key. Offline replay accepts only an actor reached
through this explicit successor chain and authorised at the revoke time. An unrelated issuer key is not enough.

This historical verification rule does not change existing register write adapters. Their ordinary replay without a
trust archive still requires the original object issuer for revoke. Production writes using a rotated issuer actor
need a separately governed adapter change; this package does not claim that write path is enabled.

### Owner

Rotate through an ordinary signed `transfer` from the current owner to the new key. The new owner signs subsequent
transfers. Keep both owner generations and their validity periods in the archive. A lost old key cannot sign the
rotation transfer; unsigned recovery is not included.

### Register receipt signer

Each receipt is checked at its own `observed_at`. Keep old and new `register` keys with the exact receipt network.
Do not re-sign old receipts. The export must contain the receipts required by the register profile and at least one
final authoritative head receipt.

### Proof export signer

Each export retains the exporter that was valid at its own `exported_at`. Old and new exports can verify side by side
when both generations are archived. An export at or after the old key's `valid_to` is rejected.

## Respond to compromise

1. Establish and document `T` from available evidence. The tool neither discovers that time nor provides a trusted
   timestamp service.
2. Use v2 and set the affected entry's `compromised_from` to `T` in UTC millisecond form. Do not alter old proofs.
3. Retain the entry for pre-`T` verification. Events at/after `T` fail with `invalid_signature`; the report's `detail`
   identifies the key and event or receipt index when the failure belongs to history.
4. Rotate to an independent new generation and revoke affected objects under the separate business policy. Key
   compromise and object revocation are different operations.
5. Test both boundaries: immediately before `T` remains valid if inside the validity interval; exactly at `T` fails.

## What verifiers need

Provide the unchanged proof and a complete, authenticated trust archive containing every issuer, owner, register and
export key actually used by its history. A missing old key is a specific failure, not something an embedded public
key or successor silently repairs. Fabric additionally requires its separate MSP archive.

Local deterministic examples:

```text
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- verify test-vectors/offline/rotation/rotated-history.vdo-proof.json --trust test-vectors/offline/rotation/trust-archive-v2.json --json --lang en
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- verify test-vectors/offline/rotation/rotated-history-legacy-exporter.vdo-proof.json --trust test-vectors/offline/rotation/trust-archive-v2.json --json --lang en
```

The same directory contains compromise, gap, wrong-role, duplicate-key, missing-key and tamper vectors. Keys are
synthetic and derived at test time; no private keys are stored.

The archive is a local policy file, not a signed proof. Protect its integrity and authenticity through file
permissions, review and the distribution channel. Structural tampering is rejected, but a deliberately changed
policy time cannot be distinguished from a legitimate update by the file alone.

## Not covered

- HSMs, key servers, secret storage or production key-generation/distribution automation. The separate synthetic
  `dev-init` command in the [executable tutorial](tutorial.md) is local development tooling only.
- Automated/authenticated distribution, signed rotation receipts or persistent rollback detection between CLI runs.
- Online revocation checks, current register state, current ownership or current chain finality.
- Independent timestamp authorities or automatic determination of `T`.
- Production issuer rotation in register adapters' write path, as described above.

See the [overview](overview.md) and the normative [architecture specification](../arkitektur.md).

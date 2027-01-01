# Independent Python offline verifier

`pyverify` is written from `docs/en/spec/vdo-proof-v1.md`. It uses Python 3.11+ standard-library modules and
`cryptography`; it does not import repository C# outputs, invoke `vdo`, open network connections, or start subprocesses.
The test suite additionally uses `pytest`.

From the repository's `tools` directory, with Python and `cryptography` already available:

```powershell
python -m pyverify ..\test-vectors\offline\active.vdo-proof.json --trust ..\test-vectors\offline\trust-archive.json
```

Fabric proofs also require `--msp <vdo-fabric-msp-trust-v1.json>`. An optional `--payload <file>` checks exact file
size and SHA-256. A proof containing one real-node `regtest` anchor requires `--raw-header <binary-file>`; the file
must contain the complete ScooterCoin extended header captured at export time. Simulator proofs must not use this
option. The regtest profile supports hash anchors and PostgreSQL batch anchors, not object-output transfers.

Both this verifier and the .NET CLI accept `--signature-policy allow-hybrid|classical-only|require-hybrid`.
`allow-hybrid` is the default and accepts classical and hybrid proofs under their own rules. `classical-only`
rejects every hybrid signature, while `require-hybrid` rejects every classical signature. Policy rejection reports
`unsupported_algorithm` before signature verification; it never downgrades or skips a required component.

Output is one JSON object with `result` equal to `VALID_AS_EXPORTED` or `INVALID`, an `error_code`
matching `vdo verify`, and the same numeric process exit-code mapping.

## Hybrid signatures

With `cryptography 49.0.0` or later and an OpenSSL backend with ML-DSA support, `pyverify` verifies the optional
`ed25519-mldsa44-v1` profile. It checks both Ed25519 and ML-DSA-44 over the same profile-, key- and purpose-bound
preimage. The committed vector `test-vectors/offline/hybrid/hybrid.vdo-proof.json` is the same export used by the
.NET CLI tests. An older `cryptography` or an unsupported backend reports `unsupported_algorithm`; it never accepts
only the classical component. A missing or invalid ML-DSA component is `invalid_signature`.

Run all committed offline vectors from the repository root:

```powershell
python -m pytest tools/pyverify -q -p no:cacheprovider
```

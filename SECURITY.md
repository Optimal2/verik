# Security policy

## Status of the code

Verik is early-stage software. The cryptographic code, the proof formats and the register adapters have **not** had
an independent security audit. Do not rely on Verik to protect real assets or real personal data without your own
review. The [threat model](docs/en/threat-model.md) describes which threats are addressed, which are not, and the
tests that cover each defence.

## Supported versions

There are no released versions yet. Security fixes are made on the `main` branch only.

| Version | Supported |
|---|---|
| `main` | Yes |
| Anything else | No |

## Reporting a vulnerability

Please report vulnerabilities privately. Do not open a public issue for a suspected vulnerability.

Use GitHub's private vulnerability reporting for this repository: open the **Security** tab and select
**Report a vulnerability**
(<https://github.com/Optimal2/verik/security/advisories/new>).

Include, as far as you can:

- the affected component (for example the offline verifier, a register adapter or the service API),
- the commit you tested,
- steps or a proof file that reproduce the problem, using synthetic data only,
- what an attacker gains.

Reports are handled by the maintainers at Optimal2 AB. No response time is promised at this early stage. A fix and
its advisory are published together once the fix is available.

## Scope

In scope: signature or hash verification that accepts invalid input, a proof that verifies as `VALID_AS_EXPORTED`
although it has been altered, a register adapter that accepts a conflicting or unauthorised write, and leaks of key
material from the service or the demo.

Out of scope: the development-only authentication scheme (`VdoDevelopment`), which is documented as unsuitable for
production and refuses to start in the `Production` environment; the synthetic test keys and test vectors in this
repository, which are public on purpose; and findings that require control of both the register database and its
receipt-signing key, which the threat model documents as a known limit.

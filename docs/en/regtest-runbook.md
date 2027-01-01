# Isolated ScooterCoin regtest readiness check

**Measured on 2026-12-08 against a real node:** all eleven steps passed on an isolated local ScooterCoin Core
0.20.0 regtest node (`/Scootercoin:0.20.0/`, 117-byte block headers). That run found and fixed three differences
that the simulator had hidden: JSON-RPC errors arrive with HTTP 500, a real block always holds a coinbase so the
transaction Merkle branch is never empty and is hashed in the node's little-endian byte order, and
`generatetoaddress` may return fewer blocks than requested. An older 0.18.1 node writes 80-byte headers and is
rejected at `export_proof`; it is not supported. A result on another host or node build must still be measured
there; simulator success is not evidence of real-node policy or compatibility.

The check uses synthetic data only. It creates and broadcasts one regtest transaction, mines blocks, exports a proof,
verifies it offline with C# and `tools/pyverify`, and finally invalidates the anchor block when `invalidateblock` is
available. Run it only on a disposable, isolated regtest installation.

## Prerequisites

- An operator-chosen host with a ScooterCoin Core 0.20.1-compatible node and its CLI. The repository does not install
  or start that node.
- The .NET SDK required by `global.json`, PowerShell 7 (`pwsh`), Python 3.11 or later, and the Python `cryptography`
  package.
- A checkout of this repository on the same host as the node. The shipped safety profile requires RPC on localhost.
- A dedicated empty regtest data directory. Do not use a data directory that contains any wallet or chain data worth
  keeping.

## Isolated node configuration

Create a configuration file outside the repository. The following profile disables incoming listeners and automatic
outgoing connections, and binds RPC only to loopback. Do not add `addnode`, a non-zero `connect`, peer, explorer,
exchange, mainnet, or public-testnet settings.

```ini
regtest=1
listen=0
connect=0
dnsseed=0
discover=0
upnp=0
natpmp=0
server=1
txindex=1

[regtest]
rpcbind=127.0.0.1
rpcallowip=127.0.0.1
rpcport=18443
rpcuser=<synthetic-regtest-user>
rpcpassword=<operator-generated-secret-not-stored-in-the-repository>
```

Start the node manually with the dedicated configuration and data directory, using the node distribution's documented
command. The readiness script never starts `scootercoind`, Docker, WSL, or another node process.

Create the dedicated wallet and mine enough local regtest blocks to obtain a spendable output. Adjust the CLI path and
data arguments to the chosen installation:

```powershell
scootercoin-cli -regtest createwallet "vdo-regtest"
scootercoin-cli -regtest -rpcwallet="vdo-regtest" getnewaddress
# Pass the returned address to this command:
scootercoin-cli -regtest -rpcwallet="vdo-regtest" generatetoaddress 110 "<new-regtest-address>"
scootercoin-cli -regtest getblockhash 0
```

Confirm independently that the node was started with `regtest=1`. Record the displayed genesis hash; the check compares
it with the value pinned below and refuses a different chain or genesis before any wallet or write call.

## Credentials and environment

Set these variables only in the operator session. Never commit them or place a password file in the repository:

```powershell
$env:VERIK_REGTEST_RPC_URL = 'http://127.0.0.1:18443/'
$env:VERIK_REGTEST_RPC_USER = '<synthetic-regtest-user>'
$env:VERIK_REGTEST_EXPECTED_GENESIS_HASH = '<64-lowercase-hex-characters-from-getblockhash-0>'
$env:VERIK_REGTEST_RPC_PASSWORD_FILE = 'D:\operator-only\regtest-rpc-password.txt'
```

The password file must contain only the RPC password, optionally followed by a newline. As an alternative, set
`VERIK_REGTEST_RPC_PASSWORD` in the process environment. Set exactly one of the two password variables.
`VERIK_REGTEST_WALLET_NAME` defaults to `vdo-regtest`; `VERIK_REGTEST_PYTHON` defaults to `python` and can name another
Python 3.11+ executable.
`VERIK_REGTEST_REQUEST_TIMEOUT_SECONDS` (1 to 600, default 10) raises the per-request RPC timeout. Use it when
mining a regtest block takes longer than ten seconds, for example on a loaded machine before the chain reaches
minimum difficulty.

## Run one command

From the repository root:

```powershell
pwsh -NoProfile -File scripts/regtest-check.ps1 -ReportPath artifacts/regtest/regtest-report.json
```

The command runs only the `KraverRegtestRpc=true` category. Without `VERIK_REGTEST_RPC_URL`, that xUnit category is
skipped during ordinary test runs. The command itself treats missing configuration as a failure and writes a report.

For the repository's self-contained validation mode, which hosts only the deterministic simulator on loopback and does
not start a real node, run:

```powershell
pwsh -NoProfile -File scripts/regtest-check.ps1 -Simulator -ReportPath artifacts/regtest/simulator-report.json
```

## Read the report

The UTF-8 JSON report contains:

- `overall`: `PASS` only when every required step passed; otherwise `FAIL`.
- `node_version`, `chain`, and `genesis_hash`: values observed during preflight. No credentials or RPC URL are written.
- `steps`: an ordered list with `name`, `status`, `rpc_calls`, `failed_rpc_call`, and `detail`. A failed step identifies
  the last RPC method attempted. `none` for an offline step means that no node call is expected.
- `artifacts`: paths to the exported `vdo-proof-v1`, its synthetic trust archive, and the separate binary extended block
  header used by offline verification.

The reorg step is required when the node supports `invalidateblock`. If the method is absent, the step reports `PASS`
with an explicit `not supported` detail; it does not claim that a reorg was executed. If supported, the old anchor must
no longer be confirmed and its old block must no longer be the active block at that height.

With `txindex=1` the node still returns the anchor transaction from the abandoned block after the reorg, with that
block's hash and no positive confirmation count. The RPC client does not treat this as a known transaction: when the
transaction is in neither the mempool nor a best-chain block, the next submission sends the identical raw transaction
again and the same txid can be mined in a new block. It is never reported as confirmed while only the abandoned block
contains it.

Exit code `0` means the report is `PASS`. Any failed step, failed verifier, test-runner failure, or malformed/missing
report returns non-zero. Missing operator configuration returns `2`. Read the JSON report, not just the console summary.

## Wipe the regtest data

1. Stop the node manually and wait until its process has exited. Do not delete a live data directory.
2. Confirm that the path is the dedicated disposable data directory created for this check, then remove its `regtest`
   subdirectory. For example, after verifying the literal path:

   ```powershell
   Remove-Item -LiteralPath 'D:\disposable-scootercoin-data\regtest' -Recurse -Force
   ```

3. Remove the dedicated wallet/configuration and RPC password file according to the host's secret-handling procedure.
4. Clear the session environment variables. The exported report and proof contain synthetic data and no RPC password,
   but can also be deleted when no longer needed.

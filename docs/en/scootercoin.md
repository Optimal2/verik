# ScooterCoin anchoring and verification

This page separates two implementations that use the same register boundary:

- The deterministic `scootercoin-simnet` simulator supports both `vdo-scootercoin-anchor-v1` hash receipts and
  the experimental, authoritative `vdo-scootercoin-transfer-v1` object-output history.
- `ScooterCoinRpcChain` connects to an explicitly configured local ScooterCoin Core 0.20.1 node, but the real-node
  write path supports **only hash anchors**. Simulator-style `simkey:` object-output transfers are rejected with
  `policy_denied` on that path.

No result below is a main-net result. The measurements used synthetic local regtest transactions only.

## Service RPC selection (P09f)

`Vdo.Service` now has an explicit `Register:ScooterCoin:Backend` choice. The default `simulator` retains its previous
behaviour. `rpc` binds the ordered `Register:ScooterCoinRpc:Nodes:{index}` list, per-node wallet and credentials,
confirmation depth, fee ceiling, agreement rule and bounded timeouts. JSON-RPC responses are limited to 1 MiB,
must echo the numeric request id, and redirects are disabled and rejected. There is no default endpoint. Startup checks
every node's chain, genesis and unlocked wallet before serving requests. The default chain allow-list contains only
`regtest`; main net requires both an explicit allow-list entry and the separately named `AllowMainNet` opt-in, which
is not enabled in any shipped configuration. Public RPC addresses likewise require a separate opt-in.

The service-wired RPC backend preserves the existing object-output register protocol. Its issue, transfer, pending to
final, export, failover, disagreement, startup-validation, credential-redaction and register-conformance tests all use
in-process fake JSON-RPC handlers only. `GET /health` exposes only node aliases, reachability, height, lag, agreement
state and safe diagnostic codes. These tests are not evidence from a real node.

The opt-in `Service_rpc_backend_reaches_depth_and_export_verifies_with_real_offline_cli` live test is present under
`KraverScooterCoinNod`, compiles and skips without its environment variables. **No real run of this service-wired test
is recorded in this package.** The measured run below concerns the earlier direct RPC anchor test. In addition, the
existing offline CLI profile is simulator-specific; a future live service run must establish regtest compatibility
rather than infer it from the fake suite.

## Hash anchoring, end to end

1. **Commitment.** The anchor commits to the object's current 32-byte `head_event_hash`. The data output contains
   ASCII `vdo-scootercoin-anchor-v1`, a zero byte and those 32 hash bytes. The transaction has change at output 0
   and exactly one `OP_RETURN`/nulldata output at index 1. The configured data limit is at most 80 bytes.
2. **Transaction on a real local node.** The node, not the RPC client, creates, funds, signs and decodes the raw
   transaction. The client checks chain name and genesis hash, enforces a maximum reported fee and decodes the
   transaction before sending to verify the exact output layout and commitment. `sendrawtransaction` is called at
   most once per submission. After a transport timeout the client looks up the known txid instead of blindly sending
   again. A txid counts as already known only while it is in the mempool or in a block on the observed best chain
   (`getrawtransaction`, then `getblockheader` and `getblockhash` at that height). A `txindex=1` node keeps serving a
   transaction from an abandoned block; that historical knowledge does not suppress the rebroadcast of the identical
   raw transaction after a reorg, so the anchor can be mined again under the same txid.
   `ScooterCoinAnchor` likewise retains an interrupted in-flight transaction within that instance. An exact retry
   looks up its txid before submitting and never builds a replacement; a different head is refused until that
   transaction resolves. This memory-only guard does not replace the SQL batch component's persisted crash recovery.
3. **Confirmation depth.** A new receipt is `pending`. If the transaction's block is at height `h` and the observed
   active tip is at height `t`, its depth is `t - h + 1`. The client derives depth from that observed active tip and
   does not trust an inflated `confirmations` count from one node; zero or negative counts with a block are treated as
   inactive. It becomes `final` only when that depth reaches the configured required depth, which must be at least 1.
   Refreshing a receipt observes new blocks; it does not create
   another transaction. Before signing a confirmed observation, the client also follows previous-block links from
   the observed tip to the claimed height. A transaction reported as confirmed in a competing or orphaned fork is
   rejected rather than signed as `final`. This is operational, probabilistic finality, not permanence.
4. **Merkle inclusion.** The node supplies `gettxoutproof` material. The client checks `verifytxoutproof`, extracts
   the branch and transaction index, and retains the raw transaction, txid, output index, block reference, block
   height, Merkle material and observed depth/tip in the signed receipt. The independent verifier recomputes the
   txid, checks the exact two-output layout, zero-valued commitment and positive change, and recomputes the Merkle
   root from the branch and index. The branch is capped at 20 levels, the index must be non-negative and fully
   consumed, and unambiguous duplicate target leaves are rejected without rejecting legitimate odd-level duplication.
   Before receipt signing, the observed txid and raw transaction must exactly match the transaction being refreshed,
   and the supplied Merkle branch must recompute to the header root. A successful node response is not a substitute
   for these local recomputations.
5. **Offline receipt.** The signed receipt and anchor are checked without a node. Observed confirmation depth and
   tip are declarations at export time; offline verification cannot measure the current chain. An anchor has role
   `anchor`, not `authoritative`: it does not prove that SQL or Fabric accepted a transfer, who owns the object, or
   whether its claims are true. The authoritative register must be checked separately.

For a real-node receipt, the version 1 `block_header` metadata alone is not a complete raw-header proof. The
node verifier also requires the full raw extended header as separate input. The existing CLI profile does not add
or reinterpret receipt fields to hide that limitation.

## The block-header difference from Bitcoin

Bitcoin's standard header is 80 bytes. ScooterCoin retains those first 80 bytes—version, previous-block hash,
Merkle root, time, bits and nonce—and appends:

- `prevoutStake`: 32 bytes of transaction id plus a 4-byte output index;
- `vchBlockSig`: a canonical CompactSize length followed by the block signature.

A regtest proof-of-work header with an empty signature is therefore 117 bytes: 80 + 36 + 1. A proof-of-stake
signature makes the total length variable. The displayed block hash is reversed double SHA-256 over **only the
first 80 bytes**, never over the stake outpoint or signature. The parser rejects truncation, trailing data,
non-canonical CompactSize and signatures over 64 KiB.

The separate object-output protocol does not make chain scripts understand certificate semantics. The client
replays signed history and checks that each transfer or revocation spends the previous marked object output. Those
checks have been exercised against the simulator, not enabled against a real node.

## Measured local regtest results

The following observations were recorded on 2026-12-08 with local ScooterCoin Core 0.20.1. They are measurements
of the named calls, not general compatibility claims.

| Check | Observed result |
|---|---|
| Create, fund, sign and send | The successful responses matched the Bitcoin Core 0.20-shaped RPC forms. `fundrawtransaction` accepted `changePosition=0`; its `fee` was readable and the funded transaction could be signed and sent. |
| Anchor output | A synthetic transaction with exactly one nulldata output was accepted. Other nulldata sizes and their policy boundaries were not measured. |
| Raw transaction lookup | `getrawtransaction <txid> false <blockhash>` returned the raw transaction without an extra index. The separate timeout/mempool path was not measured. |
| Merkle proof | `gettxoutproof` worked with a block hash and without an extra index; `verifytxoutproof` returned the txid. The local parser derived the correct branch, index and Merkle root from the observed flag-bit packing. |
| Regtest block generation | `listunspent`, `getnewaddress` and `generatetoaddress` worked; 110 regtest blocks were generated in this measurement. |
| Direct RPC live test | `Regtest_anchor_reaches_depth_and_verifies_offline` passed against the local node after the block-header parsing correction. |
| Service-wired RPC live test | P09f adds the test, but no real run was performed or recorded; only its in-process fake suite has passed. |
| Header assumption | The initial 80-byte assumption was falsified: the measured proof-of-work header was 117 bytes and only its first 80 bytes formed the block hash. |

The fee-cap boundary, a locked wallet's actual RPC `-13` response and legacy-versus-segwit binding remain
unmeasured in the recorded regtest run.

## Measured three-node regtest and reorganisation

Three ScooterCoin Core 0.20.1 nodes ran on the **same machine**. Node A listened; nodes B and C connected to A.
Only synthetic transactions were used.

| Test | Observed result |
|---|---|
| Block synchronisation | All three nodes reached the same height and best block. |
| Transaction sent through A | It appeared in the B and C mempools within three seconds. |
| Block mined on B | A and C followed. |
| `gettxoutproof` / `verifytxoutproof` | The proof could be fetched and verified on all three nodes, including nodes that neither sent the transaction nor mined its block. This required `txindex=1`. |
| Service live test | `Regtest_anchor_reaches_depth_and_verifies_offline` passed against node A after the header correction. |

For the reorganisation, node C was isolated with `setnetworkactive false`. A transaction sent through A received
one confirmation in a block on A. Meanwhile C produced three blocks of its own, then reconnected.

| Measurement | Before reconnection | After reconnection |
|---|---|---|
| Height A, B / C | 116 / 118 | 118 / 118, with the same best block |
| Transaction confirmations on A | 1 | 0 |
| Transaction in A's mempool | No | Yes |
| A's old block | In the main chain | `confirmations = -1` |
| `verifytxoutproof` for the old proof | Accepted | `Block not found in chain` |
| Proof for a transaction older than the split | Accepted | Accepted |

Thus one confirmation was not durable finality. The displaced transaction returned to the mempool and its receipt
must be rebuilt if it enters a later block. The old inclusion proof stopped resolving against the active chain,
while the deeper, unaffected proof remained valid. An already exported offline proof still describes only its
export-time observation; a later online observation is required to report `reorged`. If an orphaned transaction is
still valid on the new active branch, an exact simulator rebroadcast returns the same txid to the mempool instead of
mistaking historical knowledge of an inactive block for current mempool membership.

## Explicitly untested or disabled

- **Proof-of-stake blocks.** Every generated block in the three-node test was proof of work from
  `generatetoaddress`; the variable-length proof-of-stake header was not exercised.
- **Nodes on separate machines**, and network interruption while an anchor was being submitted.
- **The service connected to several real nodes at once**, including failover after a node error. P09f exercises this only against in-process fakes.
- **A reorganisation deeper than the service's configured confirmation depth.**
- **Main net and public test chains.** They were not used; main-net use is outside this repository's test boundary.
- **Real-node client-validated object-output transfers.** This profile is disabled on the real-node path, rather
  than merely lacking a successful test.
- Additional unmeasured regtest cases named above: fee-cap boundary behaviour, locked-wallet `-13`, other nulldata
  size limits, legacy/segwit binding and the client's timeout/mempool branch.

The implementation details and operator opt-in procedure are in the Swedish
[real-node guide](../drift/scootercoin-nod.md). Simulator rules and simplifications are in the
[simulator guide](../drift/scootercoin-simulering.md); the three-node raw notes are in the
[multi-node test record](../drift/scootercoin-flernodsprov.md). For the distinction between an anchor and an
authoritative register in the UI, follow the [demo walkthrough](demo.md).

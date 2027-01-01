---
title: "Verik in brief: what it is, what it enables and how secure it is"
date: 2026-12-09
status: "Overview for readers without prior knowledge. English version of ../oversikt.md."
---

# Verik in brief

Verik is a platform for digital certificates that can be checked afterwards. This page explains
what the platform does, what the link to ScooterCoin adds, and what is proven and what is
untested. It requires no prior knowledge of blockchains.

The status is as of 2026-12-09. Everything described here was measured with made-up test data on
local test networks. Nothing has been run against ScooterCoin's real network.

## The problem Verik solves

An ordinary digital certificate, such as a PDF, can be copied and changed without leaving a trace.
The person who receives it must trust the sender or call the issuer and ask.

Verik does three things about that:

1. **The issuer signs the certificate.** Any later change makes the signature invalid.
2. **Every event is added to a chain.** Issuing, transferring and revoking are separate signed
   events. Each event points to the one before it, so nobody can remove or reorder an event
   without it being noticed.
3. **A register decides what is valid.** For example, the register refuses two transfers of the
   same certificate to different recipients.

The result can be exported as a proof file. The recipient checks the file on their own computer
with the program `vdo verify`, without a network and without asking anyone.

## Three kinds of register

The same core works with three different registers. One is chosen per certificate when it is issued.

| Register | Fits when | Who you trust |
|---|---|---|
| PostgreSQL | One organisation owns and runs the register | That organisation |
| Hyperledger Fabric | Several known organisations share the register | The organisations together |
| ScooterCoin | You want an independent timestamp in an open chain | The chain's network |

PostgreSQL is the main track. ScooterCoin is an option that must be switched on explicitly.

## What ScooterCoin adds

### The fingerprint

Every event in Verik has a fingerprint: a short string of characters computed from its content.
If a single character in the event changes, the fingerprint becomes completely different. The
fingerprint reveals nothing about the content.

### Anchoring

Verik writes the fingerprint into a ScooterCoin transaction. This is called anchoring. An analogy:
you place an advertisement containing the fingerprint in a daily newspaper. The paper is printed
and distributed, so nobody can later claim that the fingerprint looked different that day. The
blockchain plays the role of the newspaper, with the difference that no single owner can reprint
the edition.

The receipt that Verik stores contains the whole chain of evidence: the transaction, the block it
ended up in and the calculation that ties them together. Whoever checks the receipt recomputes
everything and does not need to trust Verik's or the node's answers.

### Anchoring the SQL register

The most common combination is PostgreSQL as the register and ScooterCoin as the anchor. Verik
then collects a group of new events, computes one shared fingerprint for the whole group and
anchors it in a single transaction. This keeps the cost per event low.

PostgreSQL still decides what is valid. The anchor provides an outside reference point: if someone
later rewrites the database, it no longer matches what is in the chain.

## What an anchor proves and does not prove

| Proves | Does not prove |
|---|---|
| That this exact event existed when the block was created | That the claims in the certificate are true |
| That the event has not been changed since then | Who owns the certificate today |
| That it was included in a specific block in the chain | That the certificate has not been revoked after the export |

A proof file that passes gets the result `VALID_AS_EXPORTED`. It means the history was valid when
the file was exported. To know what is valid right now, you must ask the register.

## How secure and stable is it?

### What has been measured

- **The whole flow against a real node.** The check `scripts/regtest-check.ps1` passed all eleven
  steps on 2026-12-08 against a real, isolated ScooterCoin node: anchoring, waiting for
  confirmations, export, offline verification in two independent programs (C# and Python) and
  handling of a reorganised chain.
- **Three nodes and a reorganisation.** A test with three nodes on one computer showed that
  transactions and blocks spread between the nodes and that Verik detects when a block is abandoned.
- **Hostile input.** The verifier rejects altered, truncated and oversized proof files with stable
  error codes. Every defence in the threat model points to the test that proves it.
- **The check found real faults.** The run against a real node revealed three faults that the
  tests against a simulated node had hidden. All three are fixed and covered by tests.

### What has not been measured

- **The real network.** Everything ran on a local test network where blocks are created on demand.
  The main network is disabled in every shipped configuration and requires two explicit settings.
- **Several computers.** The nodes in the three-node test were on the same machine.
- **Proof of stake.** ScooterCoin's way of creating blocks on the real network has not been tested.
- **Cost and waiting time in real operation.** Fees and time to confirmation have not been measured
  outside the test network.

### Limits to be aware of

- **Finality is a probability.** An anchor counts as final after a configured number of
  confirmations. The more blocks built on top, the more expensive it is to reorganise the chain,
  but it never becomes impossible. The chain's security depends on how many take part in the network.
- **Transfers directly in the chain are disabled.** Against a real node only anchoring is
  supported. Letting the chain itself decide ownership works only in the simulator today.
- **Key management for production is missing.** Secure storage of keys in hardware, secure
  distribution of trusted keys and automatic key rotation are not included.
- **A database administrator can still cheat.** Whoever controls both the database and the signing
  key can rewrite the register. The anchor makes it detectable, not impossible.
- **Node version.** Verik supports ScooterCoin Core in the 0.20 series. Version 0.18.1 has a
  different block format and is not supported.

### Summary assessment

The technology works and has been checked end to end in a test environment. It has not been tried
in real operation. The next steps towards production are tests on several machines, measurements
under the real network's conditions and a solution for key management.

## Try it yourself

The demo bundle runs the whole flow on an ordinary computer, without installation and without a
network: [demo walkthrough](demo.md).

## Read more

| Want to know | Document |
|---|---|
| How anchoring works step by step | [ScooterCoin anchoring](scootercoin.md) |
| How SQL events are anchored in groups | [SQL anchoring](sql-anchoring.md) |
| Which threats are addressed and which are not | [Threat model](threat-model.md) |
| How the check against a real node is run | [Regtest runbook](regtest-runbook.md) |
| What each register proves, in detail | [Overview](overview.md) |
| How to use the command line and the API | [Tutorial](tutorial.md) |

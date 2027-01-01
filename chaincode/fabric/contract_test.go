// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

package main

import (
	"crypto/ed25519"
	"crypto/sha256"
	"crypto/x509"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"strings"
	"testing"

	"github.com/hyperledger/fabric-chaincode-go/shimtest"
	"github.com/hyperledger/fabric-contract-api-go/contractapi"
)

const (
	testChannel = "vdo-synthetic-channel"
	testGenesis = "00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff"
)

type testIdentity struct {
	key        keyReference
	privateKey ed25519.PrivateKey
}

type testClientIdentity string

func (identity testClientIdentity) GetID() (string, error)    { return "synthetic-client", nil }
func (identity testClientIdentity) GetMSPID() (string, error) { return string(identity), nil }
func (identity testClientIdentity) GetAttributeValue(string) (string, bool, error) {
	return "", false, nil
}
func (identity testClientIdentity) AssertAttributeValue(string, string) error { return nil }
func (identity testClientIdentity) GetX509Certificate() (*x509.Certificate, error) {
	return nil, nil
}

type issueFixture struct {
	objectRaw      string
	eventRaw       string
	object         vdoObject
	event          vdoEvent
	requestHash    string
	idempotencyKey string
}

func TestInitObservesChannelGenesisAndMSPPolicy(t *testing.T) {
	ctx := newContext(t, "Org1MSP", "init")
	contract := new(Contract)
	rawConfig := testConfig(t)
	if err := contract.Configure(ctx, rawConfig); err != nil {
		t.Fatal(err)
	}
	var config configuration
	readState(t, ctx, "vdo:config", &config)
	if config.ChannelID != testChannel || config.GenesisHash != testGenesis || strings.Join(config.AllowedMSPs, ",") != "Org1MSP,Org2MSP" {
		t.Fatalf("unexpected channel configuration: %+v", config)
	}
	if networkID(config) != testChannel+":"+testGenesis {
		t.Fatal("network binding is not channel plus genesis hash")
	}
}

func TestIssueTransferRevokeAndReads(t *testing.T) {
	ctx := newContext(t, "Org1MSP", "init")
	contract := new(Contract)
	mustInit(t, contract, ctx)
	fixture := makeIssue(t, "issue-read", "issue-key")
	result := invokeIssue(t, contract, ctx, fixture, "tx-issue")
	assertCommit(t, result, fixture.event.EventHash, 0, "tx-issue")
	assertHead(t, contract, ctx, fixture.object.ObjectID, fixture.event.EventHash, 0, "active", fixture.object.Owner)
	assertHistory(t, contract, ctx, fixture.object.ObjectID, []string{fixture.event.EventHash})

	transfer := makeEvent(t, fixture, "transfer", 1, fixture.event.EventHash, "transfer-key")
	ctx.GetStub().(*shimtest.MockStub).MockTransactionStart("tx-transfer")
	result, err := contract.Transfer(ctx, transfer.eventRaw, fixture.event.EventHash, "transfer-key", requestHash("transfer", transfer.eventRaw, fixture.event.EventHash, "transfer-key"))
	if err != nil {
		t.Fatal(err)
	}
	assertCommit(t, result, transfer.event.EventHash, 1, "tx-transfer")
	recipient := *transfer.event.Recipient
	assertHead(t, contract, ctx, fixture.object.ObjectID, transfer.event.EventHash, 1, "active", recipient)
	assertHistory(t, contract, ctx, fixture.object.ObjectID, []string{fixture.event.EventHash, transfer.event.EventHash})

	revoke := makeRevoke(t, fixture, transfer, "revoke-key")
	ctx.GetStub().(*shimtest.MockStub).MockTransactionStart("tx-revoke")
	result, err = contract.Revoke(ctx, revoke.eventRaw, transfer.event.EventHash, "revoke-key", requestHash("revoke", revoke.eventRaw, transfer.event.EventHash, "revoke-key"))
	if err != nil {
		t.Fatal(err)
	}
	assertCommit(t, result, revoke.event.EventHash, 2, "tx-revoke")
	assertHead(t, contract, ctx, fixture.object.ObjectID, revoke.event.EventHash, 2, "revoked", recipient)
	assertHistory(t, contract, ctx, fixture.object.ObjectID, []string{fixture.event.EventHash, transfer.event.EventHash, revoke.event.EventHash})

	page, err := contract.GetHistory(ctx, fixture.object.ObjectID, -1, 1)
	if err != nil {
		t.Fatal(err)
	}
	var decoded struct {
		Events []json.RawMessage `json:"events"`
		Next   *int64            `json:"next_after_sequence"`
	}
	if err := json.Unmarshal([]byte(page), &decoded); err != nil || len(decoded.Events) != 1 || decoded.Next == nil || *decoded.Next != 0 {
		t.Fatalf("unexpected history page: %s (%v)", page, err)
	}
	replay, err := contract.Replay(ctx, "", 10)
	if err != nil || strings.Count(replay, "\"cursor\"") != 3 {
		t.Fatalf("unexpected replay: %s (%v)", replay, err)
	}
}

func TestExactIdempotencyAndChangedRequestConflict(t *testing.T) {
	ctx := newContext(t, "Org1MSP", "init")
	contract := new(Contract)
	mustInit(t, contract, ctx)
	fixture := makeIssue(t, "idem", "idem-key")
	first := invokeIssue(t, contract, ctx, fixture, "tx-original")
	second := invokeIssue(t, contract, ctx, fixture, "tx-retry")
	if first != second {
		t.Fatalf("idempotent retry changed result: %s != %s", first, second)
	}
	assertHistory(t, contract, ctx, fixture.object.ObjectID, []string{fixture.event.EventHash})
	other := makeIssue(t, "idem-other", "idem-key")
	_, err := contract.Issue(ctx, other.objectRaw, other.eventRaw, "idem-key", other.requestHash)
	assertCode(t, err, "idempotency_conflict")
}

func TestCompetingTransferHasOneHeadAndLoserConflict(t *testing.T) {
	ctx := newContext(t, "Org1MSP", "init")
	contract := new(Contract)
	mustInit(t, contract, ctx)
	fixture := makeIssue(t, "race", "issue-race")
	invokeIssue(t, contract, ctx, fixture, "tx-race-issue")
	winner := makeEvent(t, fixture, "transfer", 1, fixture.event.EventHash, "winner-key")
	loser := makeEvent(t, fixture, "transfer", 1, fixture.event.EventHash, "loser-key")
	if _, err := contract.Transfer(ctx, winner.eventRaw, fixture.event.EventHash, "winner-key", requestHash("transfer", winner.eventRaw, fixture.event.EventHash, "winner-key")); err != nil {
		t.Fatal(err)
	}
	_, err := contract.Transfer(ctx, loser.eventRaw, fixture.event.EventHash, "loser-key", requestHash("transfer", loser.eventRaw, fixture.event.EventHash, "loser-key"))
	assertCode(t, err, "conflicting_transfer")
	assertHistory(t, contract, ctx, fixture.object.ObjectID, []string{fixture.event.EventHash, winner.event.EventHash})
}

func TestUnauthorizedMSPGetsPolicyDeniedWithoutEvent(t *testing.T) {
	allowed := newContext(t, "Org1MSP", "init")
	contract := new(Contract)
	mustInit(t, contract, allowed)
	fixture := makeIssue(t, "policy", "policy-key")
	denied := newContextOnStub(t, allowed.GetStub().(*shimtest.MockStub), "Org3MSP", "denied")
	_, err := contract.Issue(denied, fixture.objectRaw, fixture.eventRaw, "policy-key", fixture.requestHash)
	assertCode(t, err, "policy_denied")
	if _, err := contract.GetObject(allowed, fixture.object.ObjectID); errorCode(err) != "not_found" {
		t.Fatalf("unauthorized write changed world state: %v", err)
	}
}

func TestInvalidSignatureIsRejected(t *testing.T) {
	ctx := newContext(t, "Org1MSP", "init")
	contract := new(Contract)
	mustInit(t, contract, ctx)
	fixture := makeIssue(t, "bad-signature", "bad-signature-key")
	var event map[string]any
	if err := json.Unmarshal([]byte(fixture.eventRaw), &event); err != nil {
		t.Fatal(err)
	}
	event["signatures"] = []any{map[string]any{"suite": "ed25519", "key_id": fixture.object.Issuer.KeyID, "value": base64.RawURLEncoding.EncodeToString(make([]byte, 64))}}
	raw, err := canonicalJSON(event)
	if err != nil {
		t.Fatal(err)
	}
	_, err = contract.Issue(ctx, fixture.objectRaw, string(raw), "bad-signature-key", fixture.requestHash)
	assertCode(t, err, "invalid_signature")
}

func TestEndorserExecutionIsByteForByteDeterministic(t *testing.T) {
	first := newContext(t, "Org1MSP", "same-transaction")
	second := newContext(t, "Org2MSP", "same-transaction")
	mustInit(t, new(Contract), first)
	mustInit(t, new(Contract), second)
	fixture := makeIssue(t, "deterministic", "deterministic-key")
	firstResult, firstErr := new(Contract).Issue(first, fixture.objectRaw, fixture.eventRaw, "deterministic-key", fixture.requestHash)
	secondResult, secondErr := new(Contract).Issue(second, fixture.objectRaw, fixture.eventRaw, "deterministic-key", fixture.requestHash)
	if firstErr != nil || secondErr != nil || firstResult != secondResult {
		t.Fatalf("different endorsement results: %q/%v and %q/%v", firstResult, firstErr, secondResult, secondErr)
	}
	for _, key := range []string{objectStateKey(fixture.object.ObjectID), headStateKey(fixture.object.ObjectID), eventStateKey(fixture.object.ObjectID, 0), replayStateKey(1)} {
		left, _ := first.GetStub().GetState(key)
		right, _ := second.GetStub().GetState(key)
		if string(left) != string(right) {
			t.Fatalf("different writes for %s: %s != %s", key, left, right)
		}
	}
}

func TestRevokeIsTerminal(t *testing.T) {
	ctx := newContext(t, "Org1MSP", "init")
	contract := new(Contract)
	mustInit(t, contract, ctx)
	fixture := makeIssue(t, "terminal", "terminal-issue")
	invokeIssue(t, contract, ctx, fixture, "terminal-tx")
	revoke := makeRevoke(t, fixture, issueFixture{object: fixture.object, event: fixture.event}, "terminal-revoke")
	if _, err := contract.Revoke(ctx, revoke.eventRaw, fixture.event.EventHash, "terminal-revoke", requestHash("revoke", revoke.eventRaw, fixture.event.EventHash, "terminal-revoke")); err != nil {
		t.Fatal(err)
	}
	transfer := makeEvent(t, fixture, "transfer", 1, revoke.event.EventHash, "after-revoke")
	transfer.event.Sequence = 1
	_, err := contract.Transfer(ctx, transfer.eventRaw, revoke.event.EventHash, "after-revoke", requestHash("transfer", transfer.eventRaw, revoke.event.EventHash, "after-revoke"))
	assertCode(t, err, "revoked")
}

func TestCanonicalJSONRejectsNonCanonicalInputAndMatchesJCSNumbers(t *testing.T) {
	ctx := newContext(t, "Org1MSP", "init")
	contract := new(Contract)
	mustInit(t, contract, ctx)
	fixture := makeIssue(t, "canonical", "canonical-key")
	_, err := contract.Issue(ctx, "{ \"format\":\"vdo-object-v1\"}", fixture.eventRaw, "canonical-key", fixture.requestHash)
	assertCode(t, err, "invalid_object")
	cases := map[string]string{"1e-7": "1e-7", "0.000001": "0.000001", "1e20": "100000000000000000000", "1e21": "1e+21", "-0": "0"}
	for input, expected := range cases {
		canonical, err := canonicalJSONBytes([]byte(input))
		if err != nil || string(canonical) != expected {
			t.Errorf("JCS(%s) = %s, %v; want %s", input, canonical, err, expected)
		}
	}
}

func newContext(t *testing.T, mspID, txID string) contractapi.TransactionContextInterface {
	t.Helper()
	stub := shimtest.NewMockStub("vdo-fabric-chaincode-v1", nil)
	return newContextOnStub(t, stub, mspID, txID)
}

func newContextOnStub(t *testing.T, stub *shimtest.MockStub, mspID, txID string) contractapi.TransactionContextInterface {
	t.Helper()
	stub.Creator = []byte("synthetic-" + mspID)
	stub.MockTransactionStart(txID)
	ctx := new(contractapi.TransactionContext)
	ctx.SetStub(stub)
	ctx.SetClientIdentity(testClientIdentity(mspID))
	return ctx
}

func testConfig(t *testing.T) string {
	t.Helper()
	raw, err := jsonBytes(configuration{ChannelID: testChannel, GenesisHash: testGenesis, AllowedMSPs: []string{"Org1MSP", "Org2MSP"}})
	if err != nil {
		t.Fatal(err)
	}
	return string(raw)
}

func mustInit(t *testing.T, contract *Contract, ctx contractapi.TransactionContextInterface) {
	t.Helper()
	if err := contract.Configure(ctx, testConfig(t)); err != nil {
		t.Fatal(err)
	}
}

func makeIdentity(label string) testIdentity {
	seed := sha256.Sum256([]byte("vdo-fabric-synthetic-key\x00" + label))
	privateKey := ed25519.NewKeyFromSeed(seed[:])
	publicKey := privateKey.Public().(ed25519.PublicKey)
	digest := sha256.Sum256(publicKey)
	return testIdentity{
		privateKey: privateKey,
		key: keyReference{
			KeyID:     "vdo-key:" + base64.RawURLEncoding.EncodeToString(digest[:]),
			Suite:     "ed25519",
			PublicKey: base64.RawURLEncoding.EncodeToString(publicKey),
		},
	}
}

func makeIssue(t *testing.T, objectLabel, idempotencyKey string) issueFixture {
	t.Helper()
	issuer := makeIdentity("issuer")
	owner := makeIdentity("owner-a")
	uuid := syntheticUUID(objectLabel)
	object := vdoObject{
		Format: "vdo-object-v1", ObjectID: uuid, Issuer: issuer.key, Owner: owner.key,
		CreatedAt: "2026-12-08T10:15:30.123Z", Claims: json.RawMessage(`{"course":"DEMO-1"}`), Payload: json.RawMessage("null"),
		Register:      registerReference{Track: "fabric", Network: testChannel + ":" + testGenesis, ProtocolVersion: protocolVersion},
		HashAlgorithm: "sha-256", IssuerSignature: signature{Suite: "ed25519", KeyID: issuer.key.KeyID, Value: "AA"},
	}
	unsignedRaw, err := jsonBytes(object)
	if err != nil {
		t.Fatal(err)
	}
	var unsigned map[string]any
	_ = json.Unmarshal(unsignedRaw, &unsigned)
	delete(unsigned, "issuer_signature")
	canonical, _ := canonicalJSON(unsigned)
	objectDigest := sha256.Sum256(append([]byte("vdo-object-v1\x00"), canonical...))
	object.IssuerSignature = sign(issuer, "vdo-object-signature-v1\x00", objectDigest[:])
	objectRaw, err := jsonBytes(object)
	if err != nil {
		t.Fatal(err)
	}
	objectHash := base64.RawURLEncoding.EncodeToString(objectDigest[:])
	event := vdoEvent{
		EventVersion: 1, Sequence: 0, Operation: "issue", ObjectID: uuid, ObjectHash: objectHash,
		Actor: issuer.key, Recipient: &owner.key, OccurredAt: "2026-12-08T10:15:30.123Z",
		EventHash: base64.RawURLEncoding.EncodeToString(make([]byte, 32)), Signatures: []signature{{Suite: "ed25519", KeyID: issuer.key.KeyID, Value: "AA"}},
	}
	eventRaw := signEvent(t, issuer, &event)
	return issueFixture{objectRaw: string(objectRaw), eventRaw: eventRaw, object: object, event: event, requestHash: issueRequestHash(t, string(objectRaw), eventRaw, idempotencyKey), idempotencyKey: idempotencyKey}
}

func makeEvent(t *testing.T, issue issueFixture, operation string, sequence int64, previousHash, label string) issueFixture {
	t.Helper()
	actor := makeIdentity("owner-a")
	if sequence > 1 {
		actor = makeIdentity("owner-b")
	}
	recipient := makeIdentity("owner-b")
	if strings.Contains(label, "loser") {
		recipient = makeIdentity("owner-c")
	}
	event := vdoEvent{
		EventVersion: 1, Sequence: sequence, Operation: operation, ObjectID: issue.object.ObjectID, ObjectHash: issue.event.ObjectHash,
		PreviousHash: &previousHash, Actor: actor.key, Recipient: &recipient.key, OccurredAt: "2026-12-08T10:15:30.123Z",
		EventHash: base64.RawURLEncoding.EncodeToString(make([]byte, 32)), Signatures: []signature{{Suite: "ed25519", KeyID: actor.key.KeyID, Value: "AA"}},
	}
	raw := signEvent(t, actor, &event)
	return issueFixture{object: issue.object, eventRaw: raw, event: event}
}

func makeRevoke(t *testing.T, issue, previous issueFixture, label string) issueFixture {
	t.Helper()
	issuer := makeIdentity("issuer")
	reason := eventReason{Code: "synthetic_revoked"}
	event := vdoEvent{
		EventVersion: 1, Sequence: previous.event.Sequence + 1, Operation: "revoke", ObjectID: issue.object.ObjectID,
		ObjectHash: issue.event.ObjectHash, PreviousHash: &previous.event.EventHash, Actor: issuer.key,
		OccurredAt: "2026-12-08T10:15:30.123Z", Reason: &reason,
		EventHash: base64.RawURLEncoding.EncodeToString(make([]byte, 32)), Signatures: []signature{{Suite: "ed25519", KeyID: issuer.key.KeyID, Value: "AA"}},
	}
	raw := signEvent(t, issuer, &event)
	return issueFixture{object: issue.object, eventRaw: raw, event: event}
}

func signEvent(t *testing.T, identity testIdentity, event *vdoEvent) string {
	t.Helper()
	raw, err := jsonBytes(*event)
	if err != nil {
		t.Fatal(err)
	}
	var unsigned map[string]any
	_ = json.Unmarshal(raw, &unsigned)
	delete(unsigned, "event_hash")
	delete(unsigned, "signatures")
	canonical, _ := canonicalJSON(unsigned)
	digest := sha256.Sum256(append([]byte("vdo-event-v1\x00"), canonical...))
	event.EventHash = base64.RawURLEncoding.EncodeToString(digest[:])
	event.Signatures = []signature{sign(identity, "vdo-event-signature-v1\x00", digest[:])}
	raw, err = jsonBytes(*event)
	if err != nil {
		t.Fatal(err)
	}
	return string(raw)
}

func sign(identity testIdentity, domain string, digest []byte) signature {
	value := ed25519.Sign(identity.privateKey, append([]byte(domain), digest...))
	return signature{Suite: identity.key.Suite, KeyID: identity.key.KeyID, Value: base64.RawURLEncoding.EncodeToString(value)}
}

func invokeIssue(t *testing.T, contract *Contract, ctx contractapi.TransactionContextInterface, fixture issueFixture, txID string) string {
	t.Helper()
	ctx.GetStub().(*shimtest.MockStub).MockTransactionStart(txID)
	result, err := contract.Issue(ctx, fixture.objectRaw, fixture.eventRaw, fixture.idempotencyKey, fixture.requestHash)
	if err != nil {
		t.Fatal(err)
	}
	return result
}

func issueRequestHash(t *testing.T, objectRaw, eventRaw, key string) string {
	t.Helper()
	request := map[string]any{"operation": "issue", "object": json.RawMessage(objectRaw), "event": json.RawMessage(eventRaw), "idempotency_key": key}
	raw, err := jsonBytes(request)
	if err != nil {
		t.Fatal(err)
	}
	digest := sha256.Sum256(raw)
	return base64.RawURLEncoding.EncodeToString(digest[:])
}

func requestHash(operation, eventRaw, previous, key string) string {
	request := map[string]any{"operation": operation, "event": json.RawMessage(eventRaw), "expected_previous_hash": previous, "idempotency_key": key}
	raw, _ := jsonBytes(request)
	digest := sha256.Sum256(raw)
	return base64.RawURLEncoding.EncodeToString(digest[:])
}

func assertCommit(t *testing.T, raw, eventHash string, sequence int64, txID string) {
	t.Helper()
	var result map[string]any
	if err := json.Unmarshal([]byte(raw), &result); err != nil || result["status"] != "committed" || result["event_hash"] != eventHash || result["sequence"] != float64(sequence) || result["txid"] != txID {
		t.Fatalf("unexpected commit: %s (%v)", raw, err)
	}
}

func assertHead(t *testing.T, contract *Contract, ctx contractapi.TransactionContextInterface, objectID, eventHash string, sequence int64, state string, owner keyReference) {
	t.Helper()
	raw, err := contract.GetHead(ctx, objectID)
	if err != nil {
		t.Fatal(err)
	}
	var head storedHead
	if err := json.Unmarshal([]byte(raw), &head); err != nil || head.EventHash != eventHash || head.Sequence != sequence || head.State != state || head.Owner != owner {
		t.Fatalf("unexpected head: %s (%v)", raw, err)
	}
}

func assertHistory(t *testing.T, contract *Contract, ctx contractapi.TransactionContextInterface, objectID string, expected []string) {
	t.Helper()
	raw, err := contract.GetHistory(ctx, objectID, -1, 1000)
	if err != nil {
		t.Fatal(err)
	}
	var page struct {
		Events []vdoEvent `json:"events"`
	}
	if err := json.Unmarshal([]byte(raw), &page); err != nil || len(page.Events) != len(expected) {
		t.Fatalf("unexpected history: %s (%v)", raw, err)
	}
	for index, event := range page.Events {
		if event.EventHash != expected[index] {
			t.Fatalf("event %d = %s, want %s", index, event.EventHash, expected[index])
		}
	}
}

func readState(t *testing.T, ctx contractapi.TransactionContextInterface, key string, destination any) {
	t.Helper()
	raw, err := ctx.GetStub().GetState(key)
	if err != nil || raw == nil {
		t.Fatalf("missing state %s: %v", key, err)
	}
	if err := json.Unmarshal(raw, destination); err != nil {
		t.Fatal(err)
	}
}

func assertCode(t *testing.T, err error, expected string) {
	t.Helper()
	if errorCode(err) != expected {
		t.Fatalf("error = %v, want %s", err, expected)
	}
}

func errorCode(err error) string {
	if err == nil {
		return ""
	}
	if strings.HasPrefix(err.Error(), "VDO:") {
		return strings.TrimPrefix(err.Error(), "VDO:")
	}
	if strings.Contains(err.Error(), "VDO:") {
		return strings.TrimPrefix(err.Error()[strings.Index(err.Error(), "VDO:"):], "VDO:")
	}
	return err.Error()
}

func syntheticUUID(label string) string {
	digest := sha256.Sum256([]byte("vdo-fabric-synthetic-object\x00" + label))
	hexValue := hex.EncodeToString(digest[:16])
	return hexValue[:8] + "-" + hexValue[8:12] + "-" + hexValue[12:16] + "-" + hexValue[16:20] + "-" + hexValue[20:32]
}

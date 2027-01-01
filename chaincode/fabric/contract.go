// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

package main

import (
	"crypto/sha256"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"sort"
	"strconv"
	"strings"

	"github.com/hyperledger/fabric-contract-api-go/contractapi"
)

// Contract implements the deterministic vdo-fabric-chaincode-v1 world-state boundary.
type Contract struct {
	contractapi.Contract
}

func (c *Contract) Configure(ctx contractapi.TransactionContextInterface, rawConfiguration string) error {
	var config configuration
	if err := decodeCanonical([]byte(rawConfiguration), &config); err != nil {
		return fail("invalid_object")
	}
	if config.ChannelID == "" || !channelName(config.ChannelID) || !lowerHexHash(config.GenesisHash) || len(config.AllowedMSPs) < 2 {
		return fail("policy_denied")
	}
	ordered := append([]string{}, config.AllowedMSPs...)
	sort.Strings(ordered)
	for index, msp := range ordered {
		if msp == "" || index > 0 && ordered[index-1] == msp {
			return fail("policy_denied")
		}
	}
	config.AllowedMSPs = ordered
	if !contains(ordered, submittingMSP(ctx)) {
		return fail("policy_denied")
	}
	if exists, err := stateExists(ctx, "vdo:config"); err != nil || exists {
		return fail("already_exists")
	}
	return putJSON(ctx, "vdo:config", config)
}

func (c *Contract) Issue(ctx contractapi.TransactionContextInterface, rawObject, rawEvent, idempotencyKey, requestHash string) (string, error) {
	config, err := requirePolicy(ctx)
	if err != nil {
		return "", err
	}
	if !validIdempotency(idempotencyKey) || !validRequestHash(requestHash) {
		return "", fail("invalid_object")
	}
	var object vdoObject
	if err := decodeCanonical([]byte(rawObject), &object); err != nil {
		return "", fail("invalid_object")
	}
	if object.Register.Network != networkID(config) {
		return "", fail("policy_denied")
	}
	objectHash, err := canonicalObjectHash([]byte(rawObject), &object)
	if err != nil {
		return "", err
	}
	var event vdoEvent
	if err := decodeCanonical([]byte(rawEvent), &event); err != nil {
		return "", fail("invalid_event")
	}
	if err := canonicalEventHash([]byte(rawEvent), &event); err != nil {
		return "", err
	}
	if event.Sequence != 0 || event.Operation != "issue" || event.ObjectID != object.ObjectID ||
		event.ObjectHash != objectHash || event.PreviousHash != nil || event.Actor != object.Issuer ||
		event.Recipient == nil || *event.Recipient != object.Owner || event.Reason != nil {
		return "", fail("invalid_event")
	}
	idempotencyID := idempotencyStateKey(idempotencyKey)
	repeated, err := getIdempotency(ctx, idempotencyID, requestHash)
	if err != nil {
		return "", err
	}
	if repeated != nil {
		return commitRecord(*repeated)
	}
	objectKey := objectStateKey(object.ObjectID)
	for _, key := range []string{objectKey, "vdo:object-hash:" + objectHash, "vdo:event-hash:" + event.EventHash} {
		exists, err := stateExists(ctx, key)
		if err != nil {
			return "", err
		}
		if exists {
			return "", fail("already_exists")
		}
	}
	txID := ctx.GetStub().GetTxID()
	if txID == "" {
		return "", fail("invalid_event")
	}
	position, err := nextReplayPosition(ctx)
	if err != nil {
		return "", err
	}
	if err := putJSON(ctx, objectKey, storedObject{Object: json.RawMessage(rawObject), ObjectHash: objectHash}); err != nil {
		return "", err
	}
	if err := putJSON(ctx, "vdo:object-hash:"+objectHash, object.ObjectID); err != nil {
		return "", err
	}
	if err := putEvent(ctx, object.ObjectID, rawEvent, event, txID, position); err != nil {
		return "", err
	}
	if err := putJSON(ctx, headStateKey(object.ObjectID), storedHead{Sequence: 0, EventHash: event.EventHash, State: "active", Owner: object.Owner}); err != nil {
		return "", err
	}
	record := idempotencyRecord{RequestHash: requestHash, ObjectID: object.ObjectID, EventHash: event.EventHash, Sequence: 0, TxID: txID}
	if err := putJSON(ctx, idempotencyID, record); err != nil {
		return "", err
	}
	return commitRecord(record)
}

func (c *Contract) Transfer(ctx contractapi.TransactionContextInterface, rawEvent, expectedPreviousHash, idempotencyKey, requestHash string) (string, error) {
	return c.append(ctx, rawEvent, expectedPreviousHash, idempotencyKey, requestHash, "transfer")
}

func (c *Contract) Revoke(ctx contractapi.TransactionContextInterface, rawEvent, expectedPreviousHash, idempotencyKey, requestHash string) (string, error) {
	return c.append(ctx, rawEvent, expectedPreviousHash, idempotencyKey, requestHash, "revoke")
}

func (c *Contract) append(ctx contractapi.TransactionContextInterface, rawEvent, expectedPreviousHash, idempotencyKey, requestHash, operation string) (string, error) {
	if _, err := requirePolicy(ctx); err != nil {
		return "", err
	}
	if !validIdempotency(idempotencyKey) || !validRequestHash(requestHash) {
		return "", fail("invalid_event")
	}
	var event vdoEvent
	if err := decodeCanonical([]byte(rawEvent), &event); err != nil {
		return "", fail("invalid_event")
	}
	if err := canonicalEventHash([]byte(rawEvent), &event); err != nil {
		return "", err
	}
	if _, err := decodeHash(expectedPreviousHash); err != nil {
		return "", fail("invalid_event")
	}
	idempotencyID := idempotencyStateKey(idempotencyKey)
	repeated, err := getIdempotency(ctx, idempotencyID, requestHash)
	if err != nil {
		return "", err
	}
	if repeated != nil {
		return commitRecord(*repeated)
	}
	objectBytes, err := ctx.GetStub().GetState(objectStateKey(event.ObjectID))
	if err != nil || objectBytes == nil {
		return "", fail("not_found")
	}
	var object storedObject
	if err := json.Unmarshal(objectBytes, &object); err != nil {
		return "", fail("invalid_object")
	}
	var objectModel vdoObject
	if err := json.Unmarshal(object.Object, &objectModel); err != nil || object.ObjectHash != event.ObjectHash {
		return "", fail("invalid_event")
	}
	headBytes, err := ctx.GetStub().GetState(headStateKey(event.ObjectID))
	if err != nil || headBytes == nil {
		return "", fail("not_found")
	}
	var head storedHead
	if err := json.Unmarshal(headBytes, &head); err != nil {
		return "", fail("invalid_event")
	}
	if head.State == "revoked" {
		return "", fail("revoked")
	}
	if head.EventHash != expectedPreviousHash {
		if operation == "transfer" {
			return "", fail("conflicting_transfer")
		}
		return "", fail("stale_head")
	}
	if event.Sequence != head.Sequence+1 || event.PreviousHash == nil || *event.PreviousHash != expectedPreviousHash || event.Operation != operation {
		return "", fail("invalid_event")
	}
	newOwner := head.Owner
	if operation == "transfer" {
		if event.Actor != head.Owner || event.Recipient == nil || event.Reason != nil {
			if event.Actor != head.Owner {
				return "", fail("wrong_owner")
			}
			return "", fail("invalid_event")
		}
		newOwner = *event.Recipient
	} else {
		if event.Actor != objectModel.Issuer || event.Recipient != nil || event.Reason == nil || event.Reason.Code == "" {
			return "", fail("invalid_event")
		}
	}
	exists, err := stateExists(ctx, "vdo:event-hash:"+event.EventHash)
	if err != nil {
		return "", err
	}
	if exists {
		return "", fail("already_exists")
	}
	txID := ctx.GetStub().GetTxID()
	position, err := nextReplayPosition(ctx)
	if err != nil {
		return "", err
	}
	if err := putEvent(ctx, event.ObjectID, rawEvent, event, txID, position); err != nil {
		return "", err
	}
	state := "active"
	if operation == "revoke" {
		state = "revoked"
	}
	newHead := storedHead{Sequence: event.Sequence, EventHash: event.EventHash, State: state, Owner: newOwner}
	if err := putJSON(ctx, headStateKey(event.ObjectID), newHead); err != nil {
		return "", err
	}
	record := idempotencyRecord{RequestHash: requestHash, ObjectID: event.ObjectID, EventHash: event.EventHash, Sequence: event.Sequence, TxID: txID}
	if err := putJSON(ctx, idempotencyID, record); err != nil {
		return "", err
	}
	return commitRecord(record)
}

func (c *Contract) GetObject(ctx contractapi.TransactionContextInterface, objectID string) (string, error) {
	if !canonicalUUID(objectID) {
		return "", fail("invalid_object")
	}
	raw, err := ctx.GetStub().GetState(objectStateKey(objectID))
	if err != nil || raw == nil {
		return "", fail("not_found")
	}
	return string(raw), nil
}

func (c *Contract) GetHead(ctx contractapi.TransactionContextInterface, objectID string) (string, error) {
	if !canonicalUUID(objectID) {
		return "", fail("invalid_event")
	}
	raw, err := ctx.GetStub().GetState(headStateKey(objectID))
	if err != nil || raw == nil {
		return "", fail("not_found")
	}
	return string(raw), nil
}

func (c *Contract) GetHistory(ctx contractapi.TransactionContextInterface, objectID string, afterSequence int64, limit int) (string, error) {
	if afterSequence < -1 || afterSequence > maxSafeInteger || limit < 1 || limit > 1000 {
		return "", fail("invalid_event")
	}
	headJSON, err := c.GetHead(ctx, objectID)
	if err != nil {
		return "", err
	}
	var head storedHead
	_ = json.Unmarshal([]byte(headJSON), &head)
	events := make([]json.RawMessage, 0)
	var next *int64
	for sequence := afterSequence + 1; sequence <= head.Sequence; sequence++ {
		if len(events) == limit {
			value := sequence - 1
			next = &value
			break
		}
		raw, err := ctx.GetStub().GetState(eventStateKey(objectID, sequence))
		if err != nil || raw == nil {
			return "", fail("invalid_event")
		}
		var stored storedEvent
		if err := json.Unmarshal(raw, &stored); err != nil {
			return "", fail("invalid_event")
		}
		events = append(events, stored.Event)
	}
	return marshalResult(map[string]any{"events": events, "next_after_sequence": next})
}

func (c *Contract) GetIdempotentResult(ctx contractapi.TransactionContextInterface, idempotencyKey, requestHash string) (string, error) {
	if !validIdempotency(idempotencyKey) || !validRequestHash(requestHash) {
		return "", fail("invalid_event")
	}
	record, err := getIdempotency(ctx, idempotencyStateKey(idempotencyKey), requestHash)
	if err != nil {
		return "", err
	}
	if record == nil {
		return "", fail("not_found")
	}
	return commitRecord(*record)
}

func (c *Contract) GetTransaction(ctx contractapi.TransactionContextInterface, objectID, eventHash string) (string, error) {
	if !canonicalUUID(objectID) {
		return "", fail("invalid_event")
	}
	if _, err := decodeHash(eventHash); err != nil {
		return "", fail("invalid_event")
	}
	raw, err := ctx.GetStub().GetState("vdo:event-hash:" + eventHash)
	if err != nil || raw == nil {
		return "", fail("not_found")
	}
	var location string
	if err := json.Unmarshal(raw, &location); err != nil || location != objectID+":"+eventHash {
		return "", fail("not_found")
	}
	headRaw, err := ctx.GetStub().GetState(headStateKey(objectID))
	if err != nil || headRaw == nil {
		return "", fail("not_found")
	}
	var head storedHead
	if err := json.Unmarshal(headRaw, &head); err != nil {
		return "", fail("invalid_event")
	}
	for sequence := int64(0); sequence <= head.Sequence; sequence++ {
		eventRaw, err := ctx.GetStub().GetState(eventStateKey(objectID, sequence))
		if err != nil || eventRaw == nil {
			return "", fail("invalid_event")
		}
		var stored storedEvent
		if err := json.Unmarshal(eventRaw, &stored); err != nil {
			return "", fail("invalid_event")
		}
		var event vdoEvent
		if err := json.Unmarshal(stored.Event, &event); err != nil {
			return "", fail("invalid_event")
		}
		if event.EventHash == eventHash {
			return marshalResult(stored)
		}
	}
	return "", fail("not_found")
}

func (c *Contract) Replay(ctx contractapi.TransactionContextInterface, afterCursor string, limit int) (string, error) {
	if limit < 1 || limit > 1000 {
		return "", fail("invalid_event")
	}
	start := int64(0)
	if afterCursor != "" {
		if !strings.HasPrefix(afterCursor, "f:") {
			return "", fail("invalid_event")
		}
		parsed, err := strconv.ParseInt(afterCursor[2:], 10, 64)
		if err != nil || parsed < 1 || afterCursor != replayCursor(parsed) {
			return "", fail("invalid_event")
		}
		start = parsed
	}
	countRaw, err := ctx.GetStub().GetState("vdo:replay-count")
	if err != nil {
		return "", err
	}
	count := int64(0)
	if countRaw != nil {
		if err := json.Unmarshal(countRaw, &count); err != nil {
			return "", fail("invalid_event")
		}
	}
	if start > count {
		return "", fail("invalid_event")
	}
	entries := make([]map[string]any, 0)
	var next *string
	for position := start + 1; position <= count; position++ {
		if len(entries) == limit {
			value := replayCursor(position - 1)
			next = &value
			break
		}
		raw, err := ctx.GetStub().GetState(replayStateKey(position))
		if err != nil || raw == nil {
			return "", fail("invalid_event")
		}
		var record replayRecord
		if err := json.Unmarshal(raw, &record); err != nil {
			return "", fail("invalid_event")
		}
		entries = append(entries, map[string]any{"cursor": replayCursor(position), "object": record.Object, "event": record.Event, "txid": record.TxID})
	}
	return marshalResult(map[string]any{"entries": entries, "next_cursor": next})
}

func putEvent(ctx contractapi.TransactionContextInterface, objectID string, rawEvent string, event vdoEvent, txID string, position int64) error {
	stored := storedEvent{Event: json.RawMessage(rawEvent), TxID: txID}
	if err := putJSON(ctx, eventStateKey(objectID, event.Sequence), stored); err != nil {
		return err
	}
	if err := putJSON(ctx, "vdo:event-hash:"+event.EventHash, objectID+":"+event.EventHash); err != nil {
		return err
	}
	objectRaw, err := ctx.GetStub().GetState(objectStateKey(objectID))
	if err != nil || objectRaw == nil {
		return fail("not_found")
	}
	var object storedObject
	if err := json.Unmarshal(objectRaw, &object); err != nil {
		return fail("invalid_object")
	}
	return putJSON(ctx, replayStateKey(position), replayRecord{Object: object.Object, Event: json.RawMessage(rawEvent), TxID: txID})
}

func nextReplayPosition(ctx contractapi.TransactionContextInterface) (int64, error) {
	raw, err := ctx.GetStub().GetState("vdo:replay-count")
	if err != nil {
		return 0, err
	}
	position := int64(1)
	if raw != nil {
		var previous int64
		if err := json.Unmarshal(raw, &previous); err != nil || previous >= maxSafeInteger {
			return 0, fail("invalid_event")
		}
		position = previous + 1
	}
	if err := putJSON(ctx, "vdo:replay-count", position); err != nil {
		return 0, err
	}
	return position, nil
}

func requirePolicy(ctx contractapi.TransactionContextInterface) (configuration, error) {
	raw, err := ctx.GetStub().GetState("vdo:config")
	if err != nil || raw == nil {
		return configuration{}, fail("policy_denied")
	}
	var config configuration
	if err := json.Unmarshal(raw, &config); err != nil || !contains(config.AllowedMSPs, submittingMSP(ctx)) {
		return configuration{}, fail("policy_denied")
	}
	return config, nil
}

func submittingMSP(ctx contractapi.TransactionContextInterface) string {
	identity := ctx.GetClientIdentity()
	if identity == nil {
		return ""
	}
	msp, err := identity.GetMSPID()
	if err != nil {
		return ""
	}
	return msp
}

func getIdempotency(ctx contractapi.TransactionContextInterface, key, requestHash string) (*idempotencyRecord, error) {
	raw, err := ctx.GetStub().GetState(key)
	if err != nil {
		return nil, err
	}
	if raw == nil {
		return nil, nil
	}
	var record idempotencyRecord
	if err := json.Unmarshal(raw, &record); err != nil {
		return nil, fail("invalid_event")
	}
	if record.RequestHash != requestHash {
		return nil, fail("idempotency_conflict")
	}
	return &record, nil
}

func putJSON(ctx contractapi.TransactionContextInterface, key string, value any) error {
	raw, err := jsonBytes(value)
	if err != nil {
		return fail("invalid_event")
	}
	return ctx.GetStub().PutState(key, raw)
}

func stateExists(ctx contractapi.TransactionContextInterface, key string) (bool, error) {
	raw, err := ctx.GetStub().GetState(key)
	return raw != nil, err
}

func commitRecord(record idempotencyRecord) (string, error) {
	return marshalResult(map[string]any{
		"status": "committed", "object_id": record.ObjectID, "event_hash": record.EventHash,
		"sequence": record.Sequence, "txid": record.TxID,
	})
}

func marshalResult(value any) (string, error) {
	raw, err := jsonBytes(value)
	if err != nil {
		return "", fail("internal")
	}
	return string(raw), nil
}

func objectStateKey(objectID string) string { return "vdo:object:" + objectID }
func headStateKey(objectID string) string   { return "vdo:head:" + objectID }
func eventStateKey(objectID string, sequence int64) string {
	return "vdo:event:" + objectID + ":" + fmt.Sprintf("%020d", sequence)
}
func replayStateKey(position int64) string { return fmt.Sprintf("vdo:replay:%020d", position) }
func replayCursor(position int64) string   { return "f:" + strconv.FormatInt(position, 10) }
func idempotencyStateKey(key string) string {
	digest := sha256.Sum256([]byte(key))
	return "vdo:idempotency:" + hex.EncodeToString(digest[:])
}
func networkID(config configuration) string { return config.ChannelID + ":" + config.GenesisHash }
func validIdempotency(value string) bool {
	return strings.TrimSpace(value) == value && value != "" && len(value) <= 256
}
func validRequestHash(value string) bool { _, err := decodeHash(value); return err == nil }
func lowerHexHash(value string) bool {
	decoded, err := hex.DecodeString(value)
	return err == nil && len(decoded) == 32 && value == strings.ToLower(value)
}
func channelName(value string) bool {
	if len(value) > 249 {
		return false
	}
	for _, character := range value {
		if !(character >= 'a' && character <= 'z' || character >= '0' && character <= '9' || character == '.' || character == '-') {
			return false
		}
	}
	return true
}
func contains(values []string, expected string) bool {
	index := sort.SearchStrings(values, expected)
	return index < len(values) && values[index] == expected
}

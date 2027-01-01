// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

package main

import (
	"bytes"
	"crypto/ecdsa"
	"crypto/ed25519"
	"crypto/elliptic"
	"crypto/sha256"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"math/big"
	"strings"
)

const (
	protocolVersion = "vdo-fabric-chaincode-v1"
	maxSafeInteger  = int64(9007199254740991)
)

type registerReference struct {
	Track           string `json:"track"`
	Network         string `json:"network"`
	ProtocolVersion string `json:"protocol_version"`
}

type keyReference struct {
	KeyID     string `json:"key_id"`
	Suite     string `json:"suite"`
	PublicKey string `json:"public_key"`
}

type signature struct {
	Suite string `json:"suite"`
	KeyID string `json:"key_id"`
	Value string `json:"value"`
}

type vdoObject struct {
	Format          string            `json:"format"`
	ObjectID        string            `json:"object_id"`
	Issuer          keyReference      `json:"issuer"`
	Owner           keyReference      `json:"owner"`
	CreatedAt       string            `json:"created_at"`
	Claims          json.RawMessage   `json:"claims"`
	Payload         json.RawMessage   `json:"payload"`
	Register        registerReference `json:"register"`
	HashAlgorithm   string            `json:"hash_algorithm"`
	IssuerSignature signature         `json:"issuer_signature"`
}

type eventReason struct {
	Code string  `json:"code"`
	Text *string `json:"text"`
}

type vdoEvent struct {
	EventVersion int           `json:"event_version"`
	Sequence     int64         `json:"sequence"`
	Operation    string        `json:"operation"`
	ObjectID     string        `json:"object_id"`
	ObjectHash   string        `json:"object_hash"`
	PreviousHash *string       `json:"previous_hash"`
	Actor        keyReference  `json:"actor"`
	Recipient    *keyReference `json:"recipient"`
	OccurredAt   string        `json:"occurred_at"`
	Reason       *eventReason  `json:"reason"`
	EventHash    string        `json:"event_hash"`
	Signatures   []signature   `json:"signatures"`
}

type configuration struct {
	ChannelID   string   `json:"channel_id"`
	GenesisHash string   `json:"genesis_hash"`
	AllowedMSPs []string `json:"allowed_msps"`
}

type storedObject struct {
	Object     json.RawMessage `json:"object"`
	ObjectHash string          `json:"object_hash"`
}

type storedEvent struct {
	Event json.RawMessage `json:"event"`
	TxID  string          `json:"txid"`
}

type storedHead struct {
	Sequence  int64        `json:"sequence"`
	EventHash string       `json:"event_hash"`
	State     string       `json:"state"`
	Owner     keyReference `json:"owner"`
}

type idempotencyRecord struct {
	RequestHash string `json:"request_hash"`
	ObjectID    string `json:"object_id"`
	EventHash   string `json:"event_hash"`
	Sequence    int64  `json:"sequence"`
	TxID        string `json:"txid"`
}

type replayRecord struct {
	Object json.RawMessage `json:"object"`
	Event  json.RawMessage `json:"event"`
	TxID   string          `json:"txid"`
}

type protocolError struct {
	Code string
}

func (e *protocolError) Error() string { return "VDO:" + e.Code }

func fail(code string) error { return &protocolError{Code: code} }

func canonicalObjectHash(raw []byte, value *vdoObject) (string, error) {
	if value.Format != "vdo-object-v1" {
		return "", fail("unsupported_version")
	}
	if value.ObjectID == "" || !canonicalUUID(value.ObjectID) || value.HashAlgorithm != "sha-256" {
		return "", fail("invalid_object")
	}
	if value.Register.Track != "fabric" || value.Register.ProtocolVersion != protocolVersion || value.Register.Network == "" {
		return "", fail("policy_denied")
	}
	if len(value.CreatedAt) != 24 || !strings.HasSuffix(value.CreatedAt, "Z") {
		return "", fail("invalid_object")
	}
	var claims any
	if err := decodeCanonical(value.Claims, &claims); err != nil {
		return "", fail("invalid_object")
	}
	if _, ok := claims.(map[string]any); !ok {
		return "", fail("invalid_object")
	}
	if err := validateKey(value.Issuer); err != nil {
		return "", err
	}
	if err := validateKey(value.Owner); err != nil {
		return "", err
	}
	var unsigned map[string]any
	if err := decodeCanonical(raw, &unsigned); err != nil {
		return "", fail("invalid_object")
	}
	delete(unsigned, "issuer_signature")
	canonical, err := canonicalJSON(unsigned)
	if err != nil {
		return "", fail("invalid_object")
	}
	digest := sha256.Sum256(append([]byte("vdo-object-v1\x00"), canonical...))
	encoded := base64.RawURLEncoding.EncodeToString(digest[:])
	if err := verifySignature(value.Issuer, value.IssuerSignature, []byte("vdo-object-signature-v1\x00"), digest[:]); err != nil {
		return "", err
	}
	return encoded, nil
}

func canonicalEventHash(raw []byte, value *vdoEvent) error {
	if value.EventVersion != 1 {
		return fail("unsupported_version")
	}
	if value.Sequence < 0 || value.Sequence > maxSafeInteger || !canonicalUUID(value.ObjectID) {
		return fail("invalid_event")
	}
	if value.Operation != "issue" && value.Operation != "transfer" && value.Operation != "revoke" {
		return fail("invalid_event")
	}
	if _, err := decodeHash(value.ObjectHash); err != nil {
		return fail("invalid_event")
	}
	if value.PreviousHash != nil {
		if _, err := decodeHash(*value.PreviousHash); err != nil {
			return fail("invalid_event")
		}
	}
	if err := validateKey(value.Actor); err != nil {
		return err
	}
	if value.Recipient != nil {
		if err := validateKey(*value.Recipient); err != nil {
			return err
		}
	}
	if len(value.OccurredAt) != 24 || !strings.HasSuffix(value.OccurredAt, "Z") || len(value.Signatures) < 1 || len(value.Signatures) > 16 {
		return fail("invalid_event")
	}
	var unsigned map[string]any
	if err := decodeCanonical(raw, &unsigned); err != nil {
		return fail("invalid_event")
	}
	delete(unsigned, "event_hash")
	delete(unsigned, "signatures")
	canonical, err := canonicalJSON(unsigned)
	if err != nil {
		return fail("invalid_event")
	}
	digest := sha256.Sum256(append([]byte("vdo-event-v1\x00"), canonical...))
	if base64.RawURLEncoding.EncodeToString(digest[:]) != value.EventHash {
		return fail("invalid_event")
	}
	found := false
	for _, candidate := range value.Signatures {
		if candidate.KeyID == value.Actor.KeyID && candidate.Suite == value.Actor.Suite {
			if found {
				return fail("invalid_signature")
			}
			found = true
			if err := verifySignature(value.Actor, candidate, []byte("vdo-event-signature-v1\x00"), digest[:]); err != nil {
				return err
			}
		}
	}
	if !found {
		return fail("invalid_signature")
	}
	return nil
}

func validateKey(key keyReference) error {
	publicKey, err := decodeBase64URL(key.PublicKey)
	if err != nil {
		return fail("invalid_object")
	}
	digest := sha256.Sum256(publicKey)
	if key.KeyID != "vdo-key:"+base64.RawURLEncoding.EncodeToString(digest[:]) {
		return fail("invalid_object")
	}
	switch key.Suite {
	case "ed25519":
		if len(publicKey) != ed25519.PublicKeySize {
			return fail("invalid_object")
		}
	case "ecdsa-secp256r1-sha256":
		if len(publicKey) != 65 || publicKey[0] != 4 {
			return fail("invalid_object")
		}
		x := new(big.Int).SetBytes(publicKey[1:33])
		y := new(big.Int).SetBytes(publicKey[33:])
		if !elliptic.P256().IsOnCurve(x, y) {
			return fail("invalid_object")
		}
	default:
		return fail("unsupported_algorithm")
	}
	return nil
}

func verifySignature(key keyReference, sig signature, domain, digest []byte) error {
	if sig.KeyID != key.KeyID || sig.Suite != key.Suite {
		return fail("invalid_signature")
	}
	signatureBytes, err := decodeBase64URL(sig.Value)
	if err != nil {
		return fail("invalid_signature")
	}
	preimage := append(append([]byte{}, domain...), digest...)
	switch key.Suite {
	case "ed25519":
		publicKey, _ := decodeBase64URL(key.PublicKey)
		if len(signatureBytes) != ed25519.SignatureSize || !ed25519.Verify(ed25519.PublicKey(publicKey), preimage, signatureBytes) {
			return fail("invalid_signature")
		}
	case "ecdsa-secp256r1-sha256":
		publicKey, _ := decodeBase64URL(key.PublicKey)
		if len(signatureBytes) != 64 {
			return fail("invalid_signature")
		}
		r := new(big.Int).SetBytes(signatureBytes[:32])
		s := new(big.Int).SetBytes(signatureBytes[32:])
		n := elliptic.P256().Params().N
		halfN := new(big.Int).Rsh(new(big.Int).Set(n), 1)
		if r.Sign() <= 0 || r.Cmp(n) >= 0 || s.Sign() <= 0 || s.Cmp(halfN) > 0 {
			return fail("invalid_signature")
		}
		x := new(big.Int).SetBytes(publicKey[1:33])
		y := new(big.Int).SetBytes(publicKey[33:])
		hash := sha256.Sum256(preimage)
		if !ecdsa.Verify(&ecdsa.PublicKey{Curve: elliptic.P256(), X: x, Y: y}, hash[:], r, s) {
			return fail("invalid_signature")
		}
	default:
		return fail("unsupported_algorithm")
	}
	return nil
}

func decodeCanonical(raw []byte, destination any) error {
	if len(raw) == 0 || len(raw) > 16*1024*1024 {
		return errors.New("invalid size")
	}
	decoder := json.NewDecoder(bytes.NewReader(raw))
	decoder.UseNumber()
	decoder.DisallowUnknownFields()
	if err := decoder.Decode(destination); err != nil {
		return err
	}
	if decoder.More() {
		return errors.New("multiple JSON values")
	}
	canonical, err := canonicalJSON(destination)
	if err != nil {
		return err
	}
	if !bytes.Equal(raw, canonical) {
		return errors.New("non-canonical JSON")
	}
	return nil
}

func decodeHash(value string) ([]byte, error) {
	decoded, err := decodeBase64URL(value)
	if err != nil || len(decoded) != 32 {
		return nil, errors.New("invalid hash")
	}
	return decoded, nil
}

func decodeBase64URL(value string) ([]byte, error) {
	if value == "" || strings.Contains(value, "=") {
		return nil, errors.New("non-canonical base64url")
	}
	decoded, err := base64.RawURLEncoding.Strict().DecodeString(value)
	if err != nil || base64.RawURLEncoding.EncodeToString(decoded) != value {
		return nil, errors.New("invalid base64url")
	}
	return decoded, nil
}

func canonicalUUID(value string) bool {
	if len(value) != 36 || value == "00000000-0000-0000-0000-000000000000" {
		return false
	}
	for index, character := range value {
		if index == 8 || index == 13 || index == 18 || index == 23 {
			if character != '-' {
				return false
			}
		} else if !((character >= '0' && character <= '9') || (character >= 'a' && character <= 'f')) {
			return false
		}
	}
	return true
}

func jsonBytes(value any) ([]byte, error) {
	encoded, err := json.Marshal(value)
	if err != nil {
		return nil, fmt.Errorf("marshal state: %w", err)
	}
	return canonicalJSONBytes(encoded)
}

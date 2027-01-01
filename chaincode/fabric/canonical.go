// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

package main

import (
	"bytes"
	"encoding/json"
	"errors"
	"math"
	"sort"
	"strconv"
	"strings"
	"unicode/utf16"
	"unicode/utf8"
)

func canonicalJSONBytes(raw []byte) ([]byte, error) {
	decoder := json.NewDecoder(bytes.NewReader(raw))
	decoder.UseNumber()
	var value any
	if err := decoder.Decode(&value); err != nil {
		return nil, err
	}
	return canonicalJSON(value)
}

func canonicalJSON(value any) ([]byte, error) {
	var output bytes.Buffer
	if err := writeCanonical(&output, value, 0); err != nil {
		return nil, err
	}
	return output.Bytes(), nil
}

func writeCanonical(output *bytes.Buffer, value any, depth int) error {
	if depth > 64 {
		return errors.New("JSON depth exceeds 64")
	}
	switch typed := value.(type) {
	case nil:
		output.WriteString("null")
	case bool:
		output.WriteString(strconv.FormatBool(typed))
	case string:
		return writeCanonicalString(output, typed)
	case json.Number:
		number, err := strconv.ParseFloat(typed.String(), 64)
		if err != nil || math.IsInf(number, 0) || math.IsNaN(number) {
			return errors.New("invalid JSON number")
		}
		output.WriteString(jcsNumber(number))
	case float64:
		if math.IsInf(typed, 0) || math.IsNaN(typed) {
			return errors.New("invalid JSON number")
		}
		output.WriteString(jcsNumber(typed))
	case int:
		output.WriteString(strconv.Itoa(typed))
	case int64:
		output.WriteString(strconv.FormatInt(typed, 10))
	case json.RawMessage:
		canonical, err := canonicalJSONBytes(typed)
		if err != nil {
			return err
		}
		output.Write(canonical)
	case map[string]any:
		keys := make([]string, 0, len(typed))
		for key := range typed {
			keys = append(keys, key)
		}
		sort.Strings(keys)
		output.WriteByte('{')
		for index, key := range keys {
			if index > 0 {
				output.WriteByte(',')
			}
			if err := writeCanonicalString(output, key); err != nil {
				return err
			}
			output.WriteByte(':')
			if err := writeCanonical(output, typed[key], depth+1); err != nil {
				return err
			}
		}
		output.WriteByte('}')
	case []any:
		output.WriteByte('[')
		for index, item := range typed {
			if index > 0 {
				output.WriteByte(',')
			}
			if err := writeCanonical(output, item, depth+1); err != nil {
				return err
			}
		}
		output.WriteByte(']')
	default:
		encoded, err := json.Marshal(typed)
		if err != nil {
			return err
		}
		decoder := json.NewDecoder(bytes.NewReader(encoded))
		decoder.UseNumber()
		var generic any
		if err := decoder.Decode(&generic); err != nil {
			return err
		}
		return writeCanonical(output, generic, depth+1)
	}
	return nil
}

func writeCanonicalString(output *bytes.Buffer, value string) error {
	if !utf8.ValidString(value) {
		return errors.New("invalid UTF-8")
	}
	output.WriteByte('"')
	for _, character := range value {
		switch character {
		case '"':
			output.WriteString("\\\"")
		case '\\':
			output.WriteString("\\\\")
		case '\b':
			output.WriteString("\\b")
		case '\t':
			output.WriteString("\\t")
		case '\n':
			output.WriteString("\\n")
		case '\f':
			output.WriteString("\\f")
		case '\r':
			output.WriteString("\\r")
		default:
			if character < 0x20 {
				output.WriteString("\\u")
				output.WriteString(padHex(int64(character), 4))
			} else if utf16.IsSurrogate(character) {
				return errors.New("unpaired surrogate")
			} else {
				output.WriteRune(character)
			}
		}
	}
	output.WriteByte('"')
	return nil
}

func jcsNumber(value float64) string {
	if value == 0 {
		return "0"
	}
	negative := value < 0
	roundTrip := strconv.FormatFloat(math.Abs(value), 'G', -1, 64)
	exponentMarker := strings.IndexAny(roundTrip, "Ee")
	mantissa := roundTrip
	exponent := int64(0)
	if exponentMarker >= 0 {
		mantissa = roundTrip[:exponentMarker]
		exponent, _ = strconv.ParseInt(roundTrip[exponentMarker+1:], 10, 32)
	}
	decimalPoint := strings.IndexByte(mantissa, '.')
	decimalPosition := len(mantissa)
	if decimalPoint >= 0 {
		decimalPosition = decimalPoint
	}
	digits := strings.ReplaceAll(mantissa, ".", "")
	leadingZeros := len(digits) - len(strings.TrimLeft(digits, "0"))
	digits = digits[leadingZeros:]
	n := int64(decimalPosition) + exponent - int64(leadingZeros)
	digits = strings.TrimRight(digits, "0")
	if digits == "" {
		return "0"
	}
	length := int64(len(digits))
	var result string
	switch {
	case length <= n && n <= 21:
		result = digits + strings.Repeat("0", int(n-length))
	case n > 0 && n <= 21:
		result = digits[:n] + "." + digits[n:]
	case n > -6 && n <= 0:
		result = "0." + strings.Repeat("0", int(-n)) + digits
	default:
		result = digits[:1]
		if length > 1 {
			result += "." + digits[1:]
		}
		scientificExponent := n - 1
		result += "e"
		if scientificExponent >= 0 {
			result += "+"
		}
		result += strconv.FormatInt(scientificExponent, 10)
	}
	if negative {
		return "-" + result
	}
	return result
}

func padHex(value int64, width int) string {
	encoded := strconv.FormatInt(value, 16)
	return strings.Repeat("0", width-len(encoded)) + encoded
}

// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

package main

import (
	"go/ast"
	"go/parser"
	"go/token"
	"path/filepath"
	"strconv"
	"strings"
	"testing"
)

func TestStaticSourceRejectsNondeterministicImportsAndCalls(t *testing.T) {
	forbiddenImports := map[string]bool{
		"time": true, "math/rand": true, "math/rand/v2": true, "crypto/rand": true,
		"net": true, "net/http": true, "os/exec": true, "syscall": true, "unsafe": true,
	}
	forbiddenCalls := map[string]bool{
		"GetTxTimestamp": true, "Now": true, "Unix": true, "UnixNano": true,
		"Read": true, "Getenv": true, "LookupEnv": true,
	}
	files, err := filepath.Glob("*.go")
	if err != nil {
		t.Fatal(err)
	}
	fileSet := token.NewFileSet()
	for _, path := range files {
		if strings.HasSuffix(path, "_test.go") {
			continue
		}
		parsed, err := parser.ParseFile(fileSet, path, nil, 0)
		if err != nil {
			t.Fatal(err)
		}
		for _, imported := range parsed.Imports {
			importPath, err := strconv.Unquote(imported.Path.Value)
			if err != nil {
				t.Fatal(err)
			}
			if forbiddenImports[importPath] {
				t.Errorf("%s imports forbidden nondeterministic/external package %s", path, importPath)
			}
		}
		ast.Inspect(parsed, func(node ast.Node) bool {
			call, ok := node.(*ast.CallExpr)
			if !ok {
				return true
			}
			selector, ok := call.Fun.(*ast.SelectorExpr)
			if ok && forbiddenCalls[selector.Sel.Name] {
				t.Errorf("%s references forbidden nondeterministic call %s", path, selector.Sel.Name)
			}
			return true
		})
	}
}

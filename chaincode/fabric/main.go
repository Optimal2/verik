// SPDX-License-Identifier: Apache-2.0
// Copyright 2026 Optimal2 AB

package main

import (
	"fmt"
	"os"

	"github.com/hyperledger/fabric-contract-api-go/contractapi"
)

func main() {
	chaincode, err := contractapi.NewChaincode(&Contract{})
	if err != nil {
		fmt.Printf("create vdo-fabric-chaincode-v1: %v\n", err)
		os.Exit(1)
	}
	if err := chaincode.Start(); err != nil {
		fmt.Printf("start vdo-fabric-chaincode-v1: %v\n", err)
		os.Exit(1)
	}
}

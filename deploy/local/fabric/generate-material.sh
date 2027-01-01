#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

set -euo pipefail
cd "$(dirname "$0")"
if [[ -d generated ]]; then
  echo "Refusing to overwrite deploy/local/fabric/generated; remove it deliberately after a full network reset." >&2
  exit 1
fi
mkdir -p generated channel-artifacts chaincode-package

docker run --rm -u "$(id -u):$(id -g)" -v "$PWD:/work" -w /work hyperledger/fabric-tools:2.5.12 \
  cryptogen generate --config=./crypto-config.yaml --output=./generated/crypto

docker run --rm -u "$(id -u):$(id -g)" -v "$PWD:/work" -w /work hyperledger/fabric-tools:2.5.12 \
  configtxgen -profile VdoChannel -channelID vdo-synthetic-channel -outputBlock ./channel-artifacts/genesis.block

(
  cd ../../../chaincode/fabric
  go mod vendor
)

docker run --rm -u "$(id -u):$(id -g)" -v "$PWD:/work" -v "$PWD/../../..:/opt/vdo/repository:ro" -w /work hyperledger/fabric-tools:2.5.12 \
  peer lifecycle chaincode package ./chaincode-package/vdo-fabric-chaincode-v1.tar.gz \
  --path /opt/vdo/repository/chaincode/fabric --lang golang --label vdo-fabric-chaincode-v1_1.0.0

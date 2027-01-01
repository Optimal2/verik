#!/usr/bin/env bash
# SPDX-License-Identifier: Apache-2.0
# Copyright 2026 Optimal2 AB

set -euo pipefail
cd "$(dirname "$0")"
if [[ ! -d generated ]]; then
  ./generate-material.sh
fi
docker compose -f compose.yaml up -d

CHANNEL=vdo-synthetic-channel
GENESIS_HASH="$(python3 genesis_hash.py channel-artifacts/genesis.block)"
ORDERER_ADMIN=/opt/vdo/generated/crypto/ordererOrganizations/orderer.synthetic.test/users/Admin@orderer.synthetic.test
ORDERER_TLS=/opt/vdo/generated/crypto/ordererOrganizations/orderer.synthetic.test/orderers/orderer.orderer.synthetic.test/tls/ca.crt

docker exec cli osnadmin channel join --channelID "$CHANNEL" \
  --config-block /opt/vdo/channel-artifacts/genesis.block -o orderer.synthetic.test:7053 \
  --ca-file "$ORDERER_TLS" --client-cert "$ORDERER_ADMIN/tls/client.crt" --client-key "$ORDERER_ADMIN/tls/client.key"

docker exec -e CORE_PEER_LOCALMSPID=Org1MSP \
  -e CORE_PEER_MSPCONFIGPATH=/opt/vdo/generated/crypto/peerOrganizations/org1.synthetic.test/users/Admin@org1.synthetic.test/msp \
  -e CORE_PEER_ADDRESS=peer0.org1.synthetic.test:7051 \
  cli peer channel join -b /opt/vdo/channel-artifacts/genesis.block

docker exec -e CORE_PEER_LOCALMSPID=Org2MSP \
  -e CORE_PEER_MSPCONFIGPATH=/opt/vdo/generated/crypto/peerOrganizations/org2.synthetic.test/users/Admin@org2.synthetic.test/msp \
  -e CORE_PEER_ADDRESS=peer0.org2.synthetic.test:7051 \
  -e CORE_PEER_TLS_ROOTCERT_FILE=/opt/vdo/generated/crypto/peerOrganizations/org2.synthetic.test/peers/peer0.org2.synthetic.test/tls/ca.crt \
  cli peer channel join -b /opt/vdo/channel-artifacts/genesis.block

install_chaincode() {
  local org="$1"
  local address="$2"
  docker exec -e "CORE_PEER_LOCALMSPID=${org}MSP" \
    -e "CORE_PEER_MSPCONFIGPATH=/opt/vdo/generated/crypto/peerOrganizations/${org}.synthetic.test/users/Admin@${org}.synthetic.test/msp" \
    -e "CORE_PEER_ADDRESS=${address}" \
    -e "CORE_PEER_TLS_ROOTCERT_FILE=/opt/vdo/generated/crypto/peerOrganizations/${org}.synthetic.test/peers/peer0.${org}.synthetic.test/tls/ca.crt" \
    cli peer lifecycle chaincode install /opt/vdo/chaincode-package/vdo-fabric-chaincode-v1.tar.gz
}
install_chaincode org1 peer0.org1.synthetic.test:7051
install_chaincode org2 peer0.org2.synthetic.test:7051
PACKAGE_ID="$(docker exec cli peer lifecycle chaincode queryinstalled | awk -F'Package ID: ' '/vdo-fabric-chaincode-v1_1.0.0/ {print $2}' | awk -F',' '{print $1}' | tail -n 1)"
if [[ -z "$PACKAGE_ID" ]]; then
  echo "Could not read the installed chaincode package ID." >&2
  exit 1
fi

approve_chaincode() {
  local org="$1"
  local address="$2"
  docker exec -e "CORE_PEER_LOCALMSPID=${org}MSP" \
    -e "CORE_PEER_MSPCONFIGPATH=/opt/vdo/generated/crypto/peerOrganizations/${org}.synthetic.test/users/Admin@${org}.synthetic.test/msp" \
    -e "CORE_PEER_ADDRESS=${address}" \
    -e "CORE_PEER_TLS_ROOTCERT_FILE=/opt/vdo/generated/crypto/peerOrganizations/${org}.synthetic.test/peers/peer0.${org}.synthetic.test/tls/ca.crt" \
    cli peer lifecycle chaincode approveformyorg -o orderer.synthetic.test:7050 --tls --cafile "$ORDERER_TLS" \
    --channelID "$CHANNEL" --name vdo-fabric-chaincode-v1 --version 1.0.0 --package-id "$PACKAGE_ID" \
    --sequence 1 --signature-policy "AND('Org1MSP.peer','Org2MSP.peer')"
}
approve_chaincode org1 peer0.org1.synthetic.test:7051
approve_chaincode org2 peer0.org2.synthetic.test:7051

docker exec cli peer lifecycle chaincode commit -o orderer.synthetic.test:7050 --tls --cafile "$ORDERER_TLS" \
  --channelID "$CHANNEL" --name vdo-fabric-chaincode-v1 --version 1.0.0 --sequence 1 \
  --signature-policy "AND('Org1MSP.peer','Org2MSP.peer')" \
  --peerAddresses peer0.org1.synthetic.test:7051 \
  --tlsRootCertFiles /opt/vdo/generated/crypto/peerOrganizations/org1.synthetic.test/peers/peer0.org1.synthetic.test/tls/ca.crt \
  --peerAddresses peer0.org2.synthetic.test:7051 \
  --tlsRootCertFiles /opt/vdo/generated/crypto/peerOrganizations/org2.synthetic.test/peers/peer0.org2.synthetic.test/tls/ca.crt

CONFIG="{\"allowed_msps\":[\"Org1MSP\",\"Org2MSP\"],\"channel_id\":\"$CHANNEL\",\"genesis_hash\":\"$GENESIS_HASH\"}"
docker exec cli peer chaincode invoke -o orderer.synthetic.test:7050 --tls --cafile "$ORDERER_TLS" \
  --channelID "$CHANNEL" --name vdo-fabric-chaincode-v1 \
  --peerAddresses peer0.org1.synthetic.test:7051 \
  --tlsRootCertFiles /opt/vdo/generated/crypto/peerOrganizations/org1.synthetic.test/peers/peer0.org1.synthetic.test/tls/ca.crt \
  --peerAddresses peer0.org2.synthetic.test:7051 \
  --tlsRootCertFiles /opt/vdo/generated/crypto/peerOrganizations/org2.synthetic.test/peers/peer0.org2.synthetic.test/tls/ca.crt \
  -c "{\"Args\":[\"Configure\",\"$CONFIG\"]}"

cat <<EOF
Local network ready. Use these synthetic test settings:
VDO_FABRIC_CHANNEL_ID=$CHANNEL
VDO_FABRIC_GENESIS_HASH=$GENESIS_HASH
VDO_FABRIC_PACKAGE_ID=$PACKAGE_ID
EOF

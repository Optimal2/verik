# Fabric-register och lokalt testnät

## Omfattning och beslut

Spåret använder `vdo-fabric-chaincode-v1`, Go Contract API enligt beslut D11 och C# i registeradaptern.
Go-modulen är `github.com/Optimal2/verik/chaincode/fabric`; `go.mod` och `go.sum` pinnar Contract API 1.2.2 och
transitiva moduler. Den medföljande nätdefinitionen använder Fabric 2.5.12. Versionerna är uttryckligen valda
för denna lokala profil; ett faktiskt godkänt live-resultat ska dokumentera den uppmätta miljön separat.

Modulen kräver Go 1.26 eller senare, eftersom de säkerhetsrättade versionerna av `golang.org/x/net`,
`golang.org/x/text` och `google.golang.org/grpc` gör det. Peer-noden bygger chaincoden i Fabrics egen
byggavbild. Det är inte uppmätt att byggavbilden för Fabric 2.5.12 har en så ny Go-version; kontrollera det
före ett live-prov och välj annars en nyare byggavbild.

Nätet har två endorserande organisationer, `Org1MSP` och `Org2MSP`, samt en syntetisk ordererorganisation.
Chaincodepolicy och adapterpolicy kräver endorsering från båda endorserande organisationer. Detta är en
utvecklingspolicy, inte en produktionsrekommendation. Inga externa peer-, orderer-, CA- eller nätverksadresser
finns i konfigurationen. Gateway-portarna bindes endast till loopback.

## Vad som testas utan Docker

Följande kommandon startar inga tjänster och använder inget externt nät:

```text
go test ./chaincode/fabric/...
dotnet test tests/Vdo.Register.Fabric.Tests/Vdo.Register.Fabric.Tests.csproj --configuration Release
```

Go-testerna använder Contract API:s stub/mocks. De kontrollerar kanoniska kommandon, objekt- och
händelsesignaturer, issue/transfer/revoke, läsningar, idempotens, policy, konkurrensregel och byteidentiska
endorseringsresultat. En statisk AST-kontroll fäller testet om produktionspaketet importerar väggklocka,
slump eller nätverks-/process-API:er, eller anropar exempelvis `GetTxTimestamp`. Tid och identitet kommer
från den signerade händelsen respektive transaktionskontexten.

`SimulatedFabricGateway` är uttryckligen en **simulator**, inte en Fabric-peer. Den modellerar två MSP:er,
bådas endorsering, MVCC-läsningsversioner, valideringsfilter, blockbildning och peer-replay. Testnycklar och
X.509-certifikat skapas vid testtillfället och sparas aldrig. Den delade konformancesviten körs oförändrad med
`Adapter=Fabric` mot denna simulator.

Simulatorn bevisar adapterlogik, felmappning, receipt-konstruktion, protobuf-bindning och offlinekontroller.
Den bevisar **inte** att en verklig peer/orderer accepterar paketet, att Fabric:s faktiska MVCC- eller
livscykelmotor beter sig likadant, eller att ett verkligt genesis-block har rätt innehåll. Tre live-tester har
trait `KraverFabricNat=true` och är överhoppade med uttrycklig orsak när deras miljövariabler saknas. Ett
överhoppat live-test räknas aldrig som godkänt.

## Receipt och offlinegaranti

Fabric-kvittots `network` är `<channel_id>:<genesis_hash>`. `details` innehåller kanal, genesis, chaincode-namn,
version och paket-ID, txid, blocknummer/hash, `VALID`, endorserande och committande organisationer samt rå
transaktions- och blockbytes. Profilen finns i `test-vectors/registers/fabric/receipt-profile-v1.json`.

`FabricReceiptVerifier` kräver ett `vdo-fabric-msp-trust-v1`-arkiv med exakta MSP-certifikat, policy och
chaincodebindning. Verifieraren kontrollerar:

1. receipt-hash, format, kanal/genesis, chaincodeversion och paket-ID mot tillitsarkivet;
2. att rå transaktion finns exakt en gång i råa blockdata och att blockets valideringsfilter anger `VALID`;
3. blocknummer och Fabric:s ASN.1 DER/SHA-256-blockhash;
4. endorser-signaturer över proposal-response-payload och identitet samt committande blocksignaturer;
5. att de verifierade organisationerna uppfyller arkivets uttryckliga policy vid observationstiden.

Resultattexten är begränsad till att transaktionen är `VALID` i det hashbundna blocket och att konfigurerade
MSP-attester är giltiga. Organisationernas oberoende har inte bedömts. Paketets godkännande är en bindning till
det lokala tillitsarkivet, inte ett oberoende bevis att paketets källkod är granskad. Beviset beskriver
exporttiden och kontrollerar inte nuvarande registertillstånd eller sanningen i off-chain-original.

## Starta det isolerade nätet

Förutsättningar på operatörsmaskinen: Docker med Compose, Bash, Go 1.26 eller senare, Python 3 och .NET 10.
Docker installeras inte av repot. Kör på en Linux-/WSL-värd med Docker-socket. Skripten vägrar skriva över
befintligt nyckelmaterial.

```bash
cd deploy/local/fabric
./generate-material.sh
./start-network.sh
```

`generate-material.sh` skapar cryptogen-/configtx-material under ignorerade kataloger och vendorar Go-moduler
för det interna chaincode-bygget. `start-network.sh` startar orderer, två peers och en CLI-container, skapar
kanalen, installerar chaincode på båda peers, godkänner och committar definition 1.0.0 med båda MSP:erna och
anropar `Configure`. Slututskriften innehåller faktisk genesis-hash och paket-ID. Spara dessa värden.

För en avsiktlig full återställning av endast detta syntetiska nät:

```bash
docker compose -f deploy/local/fabric/compose.yaml down -v
rm -rf deploy/local/fabric/generated deploy/local/fabric/channel-artifacts deploy/local/fabric/chaincode-package
```

Kommandot tar bort allt syntetiskt nät- och nyckelmaterial för profilen. Använd det inte som rutinsteg.

## Kör live-tester

Exemplet använder Org1:s syntetiska administrationsidentitet. Byt aldrig till en extern identitet eller endpoint.
Sätt värdena från startskriptet:

```bash
export VDO_FABRIC_LIVE=1
export VDO_FABRIC_ENDPOINT=https://localhost:7041
export VDO_FABRIC_CHANNEL_ID=vdo-synthetic-channel
export VDO_FABRIC_GENESIS_HASH='<från-startskriptet>'
export VDO_FABRIC_PACKAGE_ID='<från-startskriptet>'
export VDO_FABRIC_CHAINCODE_VERSION=1.0.0
export VDO_FABRIC_MSP_ID=Org1MSP
export VDO_FABRIC_CERTIFICATE_PATH="$PWD/deploy/local/fabric/generated/crypto/peerOrganizations/org1.synthetic.test/users/Admin@org1.synthetic.test/msp/signcerts/cert.pem"
export VDO_FABRIC_PRIVATE_KEY_PATH="$(echo "$PWD"/deploy/local/fabric/generated/crypto/peerOrganizations/org1.synthetic.test/users/Admin@org1.synthetic.test/msp/keystore/*_sk)"
export VDO_FABRIC_TLS_ROOT_CA_PATH="$PWD/deploy/local/fabric/generated/crypto/peerOrganizations/org1.synthetic.test/peers/peer0.org1.synthetic.test/tls/ca.crt"
export VDO_FABRIC_TLS_SERVER_NAME=peer0.org1.synthetic.test
export VDO_FABRIC_REPLAY_CAPTURE_PATH="$PWD/deploy/local/fabric/generated/replay-capture.json"
dotnet test tests/Vdo.Register.Fabric.Tests/Vdo.Register.Fabric.Tests.csproj --configuration Release --filter KraverFabricNat=true
```

Den första live-raden observerar genesis-block 0 och dess hash, commit och alla kvitto-/policyfält. Den skapar
även replay-observationen. De två andra live-raderna hoppar över tills deras extra variabler finns.

### Verklig peer-reset och replay

Efter den första live-körningen, läs observationen och återställ endast Org1-peerns syntetiska ledger:

```bash
export VDO_FABRIC_REPLAY_OBJECT_ID="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["object_id"])' "$VDO_FABRIC_REPLAY_CAPTURE_PATH")"
export VDO_FABRIC_REPLAY_EXPECTED_HEAD_HASH="$(python3 -c 'import json,sys; print(json.load(open(sys.argv[1]))["head_event_hash"])' "$VDO_FABRIC_REPLAY_CAPTURE_PATH")"
export VDO_FABRIC_REPLAY_EXPECTED_HISTORY_HASHES="$(python3 -c 'import json,sys; print(",".join(json.load(open(sys.argv[1]))["history_event_hashes"]))' "$VDO_FABRIC_REPLAY_CAPTURE_PATH")"
docker compose -f deploy/local/fabric/compose.yaml stop peer0-org1
docker compose -f deploy/local/fabric/compose.yaml rm -f peer0-org1
docker volume rm vdo-fabric-synthetic_peer1-data
docker compose -f deploy/local/fabric/compose.yaml up -d peer0-org1
docker exec -e CORE_PEER_LOCALMSPID=Org1MSP \
  -e CORE_PEER_MSPCONFIGPATH=/opt/vdo/generated/crypto/peerOrganizations/org1.synthetic.test/users/Admin@org1.synthetic.test/msp \
  -e CORE_PEER_ADDRESS=peer0.org1.synthetic.test:7051 \
  vdo-fabric-synthetic-cli-1 peer channel join -b /opt/vdo/channel-artifacts/genesis.block
dotnet test tests/Vdo.Register.Fabric.Tests/Vdo.Register.Fabric.Tests.csproj --configuration Release --filter FullyQualifiedName~Live_operator_reset_peer_replays_expected_head_and_history
```

Testet godkänner endast samma huvud och exakt samma historikhashar efter den verkliga peer:ens replay. Fel
genesis eller ogiltig transaktion får inte godkännas. Motsvarande simulatorfall kontrollerar samma regel på
modellnivå, inte den verkliga lagringen.

### Live-policy med obehörig syntetisk identitet

Skapa en tillfällig, självsignerad P-256-identitet under den ignorerade `generated/`-katalogen och ange `Org3MSP`:

```bash
mkdir -p deploy/local/fabric/generated/unauthorized
openssl req -x509 -newkey ec -pkeyopt ec_paramgen_curve:prime256v1 -nodes -days 1 \
  -subj '/CN=synthetic-unauthorized' \
  -keyout deploy/local/fabric/generated/unauthorized/client.key \
  -out deploy/local/fabric/generated/unauthorized/client.crt
export VDO_FABRIC_UNAUTHORIZED_ENDPOINT="$VDO_FABRIC_ENDPOINT"
export VDO_FABRIC_UNAUTHORIZED_MSP_ID=Org3MSP
export VDO_FABRIC_UNAUTHORIZED_CERTIFICATE_PATH="$PWD/deploy/local/fabric/generated/unauthorized/client.crt"
export VDO_FABRIC_UNAUTHORIZED_PRIVATE_KEY_PATH="$PWD/deploy/local/fabric/generated/unauthorized/client.key"
export VDO_FABRIC_UNAUTHORIZED_TLS_ROOT_CA_PATH="$VDO_FABRIC_TLS_ROOT_CA_PATH"
export VDO_FABRIC_UNAUTHORIZED_TLS_SERVER_NAME="$VDO_FABRIC_TLS_SERVER_NAME"
dotnet test tests/Vdo.Register.Fabric.Tests/Vdo.Register.Fabric.Tests.csproj --configuration Release --filter FullyQualifiedName~Live_unauthorized_client_is_policy_denied
```

Förväntat resultat är `policy_denied` och ingen validerad händelse. Enkel OpenSSL-konfiguration kan kräva
`-provider legacy` på vissa värdar; installera eller ändra inte säkerhetskomponenter för att kringgå detta.

## Lokal CI

`-MedFabricSim` inkluderar simulatorns tester och kör `go test ./chaincode/fabric/...`. Om Go saknas skrivs Go-steget
som `ÖVERHOPPAD`, inte godkänt. Utan `-MedFabricSim` filtreras Fabric-simulatorsviten bort med samma tydliga
princip som övriga lokala adaptersviter. Live-nätets `KraverFabricNat=true` inkluderas aldrig av denna växel;
det kräver det separata testfiltret och miljön ovan.

## Medvetna gränser

- Adaptern är inte registrerad i CLI. Tjänstens simulator-/gRPC-val dokumenteras i `tjanstekonfiguration.md`.
- Produktionspolicy, organisationers faktiska oberoende, certifikatrotation, private data och disaster recovery
  kräver separata beslut och tester.
- Docker och live-nätet har inte startats i utvecklingsmiljön för detta paket.

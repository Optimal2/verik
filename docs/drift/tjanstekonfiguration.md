---
title: "Lokal tjänstekonfiguration"
date: 2026-12-08
status: "Implementerad lokal profil för syntetiska prov"
---

# Lokal tjänstekonfiguration

## 1. Avgränsning

`Vdo.Service` är avsedd för lokala, syntetiska prov i detta paket. Den anropar inget externt nät förutom
den registeradapter som operatören uttryckligen konfigurerar. Standardadaptern är processens minne och
allt registerinnehåll försvinner vid omstart.

Tjänsten är **inte produktionsklar** bara för att den startar. Följande är öppna beslut och har inte
hittats på i implementationen:

- verklig autentisering och hemlighetsdistribution,
- tenantmodell och behörighetsmatris,
- produktionssäker privatnyckellagring, HSM och nyckelrotation,
- distribution och beständig rollback-policy för tillitsarkiv,
- produktionens TLS, nätverksexponering, övervakning och driftsättning.

## 2. Starta med uttryckligen genererade utvecklarnycklar

Från repots rot i PowerShell 7:

```powershell
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project src/Vdo.Service/Vdo.Service.csproj --configuration Release -- --dev-keys
```

`--dev-keys` är obligatoriskt för automatgenerering. Utan flaggan måste operatörens filsökvägar anges och
inga syntetiska nycklar skapas. Vid flaggan skapas en ny katalog under den temporära katalogen
`vdo-dev-keys`. För att välja en annan tillfällig utvecklarkatalog:

```powershell
dotnet run --project src/Vdo.Service/Vdo.Service.csproj --configuration Release -- --dev-keys --Development:KeyDirectory "$env:TEMP\vdo-dev"
```

Katalogen innehåller `trust-archive.json`, `issuer.private.json`, `owner-a.private.json`,
`owner-b.private.json`, `owner-c.private.json`, `register.private.json` och `exporter.private.json`. När PostgreSQL-ankring är aktiverad skapas även den separata
`anchor.private.json` och en tillitspost för vald simulerad kedja.
Nycklarna är P-256 och helt syntetiska. De får inte commitas eller användas som verkliga nycklar.
Startloggen anger katalogsökvägen men aldrig nyckel- eller signaturbytes. Stäng av tjänsten med Ctrl+C.

Utan `urls`-konfiguration lyssnar Kestrel på `http://127.0.0.1:5080`.

## 3. Tre snabba anrop

Hälsan är anonym:

```powershell
curl.exe http://127.0.0.1:5080/health
```

Adapter och finalitetsregel kräver den syntetiska utvecklarheadern:

```powershell
curl.exe -H "X-Vdo-Development-Key: synthetic-local-development" http://127.0.0.1:5080/v1/register
```

När ett objekt har utfärdats kan dess bevis hämtas till fil:

```powershell
curl.exe -H "X-Vdo-Development-Key: synthetic-local-development" "http://127.0.0.1:5080/v1/objects/11111111-1111-4111-8111-111111111111/proof" --output proof.vdo-proof.json
```

Byt exempel-UUID:t mot det faktiska objekt-ID:t. För att skriva ett objekt behöver klienten först skapa
och signera objektet och issue-händelsen med `Vdo.Core`/`Vdo.Crypto`. Skicka sedan den fullständiga
JSON-brödtexten enligt `docs/protokoll/api-v1.md`, exempelvis:

```powershell
curl.exe -X POST -H "X-Vdo-Development-Key: synthetic-local-development" -H "Idempotency-Key: synthetic-issue-001" -H "Content-Type: application/json" --data-binary "@issue-request.json" http://127.0.0.1:5080/v1/objects
```

Offlinekontrollen körs efter att tjänsten har stoppats. Använd den genererade katalogens tillitsarkiv:

```powershell
dotnet src/Vdo.Cli/bin/Release/net10.0/Vdo.Cli.dll verify proof.vdo-proof.json --trust "<genererad-katalog>\trust-archive.json" --json
```

Förväntat resultat är slutkod 0 och `VALID_AS_EXPORTED` för ett orört bevis från minne, PostgreSQL eller
ScooterCoin-simulatorn. En ändrad kopia ska ge icke-noll slutkod. Resultatet beskriver exporttiden, inte nuvarande
registertillstånd. För ScooterCoin anger `anchor_checks` exakt vilka åtagande-, header-, Merkle- och
objektutgångskontroller som körts. En ny export innehåller kvitto för varje händelse, så varje transfer efter issue
ska ha `previous_output_link_valid: true`. Ett äldre bevis med endast huvudkvittot kan fortfarande verifieras men visar
`not_present` för den saknade länken. `current_best_chain_checked` är alltid `false`.

## 4. Konfigurationsnycklar

Värden kan anges med vanlig ASP.NET Core-konfiguration, miljövariabler med dubbla kolon eller
kommandorad. Lägg inga verkliga hemligheter i repots filer.

| Nyckel | Standard | Regel |
|---|---|---|
| `Register:Adapter` | `memory` | Exakt `memory`, `postgresql`, `fabric` eller `scootercoin`. Endast en adapter väljs. |
| `Register:Memory:Network` | `synthetic-memory-local` | Icke-tomt syntetiskt nät-ID som objekt måste matcha exakt. |
| `Register:Memory:PrivateKeyPath` | ingen | Obligatorisk sökväg utan `--dev-keys`; sätts automatiskt av flaggan. |
| `Register:PostgreSql:ConnectionString` | ingen | Obligatorisk lokal PostgreSQL-anslutning vid valet `postgresql`; loggas aldrig och commitas inte. |
| `Register:PostgreSql:Network` | genereras med `--dev-keys` | Obligatoriskt gemet installations-UUID för PostgreSQL. |
| `Register:PostgreSql:PrivateKeyPath` | ingen | Kvittosigneringsnyckel; obligatorisk utan `--dev-keys`. |
| `Register:PostgreSql:MaxWriteAttempts` | `4` | Totalt antal skrivförsök, adapterns gräns 1–8. |
| `Register:PostgreSql:RetryBaseDelayMilliseconds` | `25` | Grundfördröjning för adapterns begränsade omkörningar. |
| `Register:PostgreSql:CommandTimeoutSeconds` | `30` | Timeout per databaskommando, adapterns gräns 1–300. |
| `Register:PostgreSql:Anchoring:Enabled` | `false` | Aktiverar SQL-batchankring endast vid explicit `true`. |
| `Register:PostgreSql:Anchoring:Backend` | `simulator` | Exakt `simulator` eller `rpc`; gäller endast aktiverad ankring. RPC kräver hela nodprofilen nedan. |
| `Register:PostgreSql:Anchoring:PrivateKeyPath` | ingen | Separat ankarsigneringsnyckel; obligatorisk vid aktivering utan `--dev-keys`. Måste vara betrodd som `register` för vald kedja. |
| `Register:PostgreSql:Anchoring:BatchSize` | `1000` | Händelser per batch, 1–10000. En ScooterCoin-transaktion per batch. |
| `Register:PostgreSql:Anchoring:PollIntervalMilliseconds` | `1000` | Begränsad återupptagningsintervall, 100–60000 ms. |
| `Register:PostgreSql:Anchoring:RequiredConfirmationDepth` | `1` | Simulatorens krävda djup, minst 1. Vid djup över 1 bryter simulatorn ett block per avläsning av ett bekräftat ankare tills djupet är nått. RPC använder i stället RPC-profilens djup. |
| `Register:PostgreSql:Anchoring:ProduceBlockOnSubmit` | `true` | Simulatorns block per inskick; `false` ger `pending` tills ett block produceras i provet. |
| `Register:PostgreSql:Anchoring:InitialBlockTime` | `1` | Första deterministiska simulerade blocktiden för SQL-ankringen. |
| `Register:Fabric:Gateway` | ingen | Obligatoriskt val: exakt `simulator` eller `grpc`. |
| `Register:Fabric:ChannelId` | ingen | Obligatoriskt kanal-ID. Tillsammans med genesis-hashen blir det registrets installationsbundna `network`. |
| `Register:Fabric:GenesisHash` | ingen | Obligatorisk gemen hexsträng på 64 tecken för kanalens genesis-block. |
| `Register:Fabric:ChaincodeName` | ingen | Obligatoriskt chaincode-namn som kvittot binds till. |
| `Register:Fabric:ChaincodeVersion` | ingen | Obligatorisk chaincode-version som kvittot binds till. |
| `Register:Fabric:PackageId` | ingen | Obligatoriskt godkänt chaincode-paket-ID, högst 256 tecken. |
| `Register:Fabric:MspId` | ingen | Obligatoriskt MSP-ID för klientidentiteten; måste finnas bland skrivorganisationerna. |
| `Register:Fabric:AllowedWritingOrganizations` | ingen | Kommaseparerad lista med minst två unika MSP-ID:n som får skriva. |
| `Register:Fabric:RequiredEndorsingOrganizations` | ingen | Kommaseparerad lista med minst två unika obligatoriska endorserare; samtliga måste vara skrivorganisationer. |
| `Register:Fabric:PrivateKeyPath` | ingen | Kvittosigneringsnyckel för Fabric-registret; obligatorisk utan `--dev-keys`. |
| `Register:Fabric:Endpoint` | ingen | Obligatorisk vid `grpc`. Ingen standardendpoint finns. Endast explicit loopback-URL tillåts. |
| `Register:Fabric:UseTls` | `true` | Vid `true` krävs `https`; vid `false` krävs `http`. Värdet måste matcha endpointens schema. |
| `Register:Fabric:CertificatePath` | ingen | Obligatorisk PEM-fil med klientens ECDSA-certifikat vid `grpc`. |
| `Register:Fabric:IdentityPrivateKeyPath` | ingen | Obligatorisk PEM-fil med matchande privat ECDSA-nyckel vid `grpc`; commitas inte. |
| `Register:Fabric:TlsRootCertificatePath` | ingen | Obligatorisk lokal PEM-rot vid TLS. |
| `Register:Fabric:TlsServerName` | ingen | Obligatoriskt förväntat TLS-servernamn vid TLS. |
| `Register:ScooterCoin:Backend` | `simulator` | Exakt `simulator` eller `rpc`. Simulatorvalet är oförändrat; `rpc` kräver samtliga nodinställningar nedan. |
| `Register:ScooterCoin:PrivateKeyPath` | ingen | Kvittosigneringsnyckel för vald ScooterCoin-backend; obligatorisk utan `--dev-keys`. |
| `Register:ScooterCoin:RequiredConfirmationDepth` | `1` | Bekräftelsedjup i den lokala simulatorn, minst 1. |
| `Register:ScooterCoin:ProduceBlockOnSubmit` | `true` | `true` producerar ett simulerat block per inskick; `false` kan ge `pending`. |
| `Register:ScooterCoin:InitialBlockTime` | `1` | Första deterministiska simulerade blocktiden. |
| `Register:ScooterCoinRpc:ExpectedChainName` | ingen | Obligatorisk kedja som alla noder måste rapportera exakt. |
| `Register:ScooterCoinRpc:AllowedChainNames` | `regtest` | Kommaseparerad explicit allow-list. Även en tillåten kedja med namnet `main` kräver den separata opt-in-inställningen nedan. |
| `Register:ScooterCoinRpc:AllowMainNet` | `false` | Separat huvudnätsopt-in. Paketet aktiverar den inte i någon medskickad konfiguration och dokumenterar inget huvudnätsexempel. |
| `Register:ScooterCoinRpc:ExpectedGenesisHash` | ingen | Obligatorisk gemen hexsträng på 64 tecken; varje nod kontrolleras vid start. |
| `Register:ScooterCoinRpc:Nodes:{index}:Alias` | ingen | Obligatoriskt, unikt och högst 64 tecken. Numerisk indexordning är failoverordningen. |
| `Register:ScooterCoinRpc:Nodes:{index}:RpcUrl` | ingen | Obligatorisk absolut HTTP(S)-URL utan userinfo. Ingen standardendpoint finns. |
| `Register:ScooterCoinRpc:Nodes:{index}:RpcUser` | ingen | Obligatoriskt RPC-användarnamn från konfiguration eller miljö; loggas inte. |
| `Register:ScooterCoinRpc:Nodes:{index}:Password` | ingen | Obligatoriskt RPC-lösenord från konfiguration eller miljö; commitas, loggas och returneras aldrig. |
| `Register:ScooterCoinRpc:Nodes:{index}:CredentialsReference` | ingen | Obligatorisk opek referens till operatörens hemlighetshanterare; används inte som lösenord och exponeras inte i diagnostik. |
| `Register:ScooterCoinRpc:Nodes:{index}:Wallet` | ingen | Obligatorisk plånbok per nod. Plånboken måste finnas och vara upplåst vid start. |
| `Register:ScooterCoinRpc:RequiredAgreementNodes` | samtliga svarande | Minst 1 och högst antalet noder. Utan nyckeln krävs alla noder som kan svara på höjdkontrollen; minst ett svar krävs alltid. |
| `Register:ScooterCoinRpc:RequiredConfirmationDepth` | `1` | Bekräftelsedjup för RPC-kvittot, minst 1. |
| `Register:ScooterCoinRpc:MaxAnchorFee` | ingen | Obligatoriskt avgiftstak i nodens myntenheter med invariant decimalform. |
| `Register:ScooterCoinRpc:RequestTimeoutMilliseconds` | `10000` | Positiv timeout per RPC-anrop. |
| `Register:ScooterCoinRpc:MaxReadRetries` | `2` | Omkörningar per nod för idempotenta läsningar, 0–5. |
| `Register:ScooterCoinRpc:RetryDelayMilliseconds` | `100` | Icke-negativ fördröjning mellan begränsade läsomkörningar. |
| `Register:ScooterCoinRpc:AllowPublicRpcUrl` | `false` | Separat opt-in för icke-loopback/icke-privat adress. Standard tillåter endast loopback, privat IP, link-local eller IPv6 ULA. |
| `Security:TrustArchivePath` | ingen | Obligatorisk `vdo-trust-archive-v1`, högst 1 MiB. |
| `Security:ExportPrivateKeyPath` | ingen | Obligatorisk privat exportnyckelfil utan `--dev-keys`. |
| `Development:Key` | `synthetic-local-development` | Värde som krävs i `X-Vdo-Development-Key`; endast lokal utveckling. |
| `Development:KeyDirectory` | temporär `vdo-dev-keys` | Föräldrakatalog för nya syntetiska nycklar med `--dev-keys`. |
| `HttpLimits:MaxBodyBytes` | `16777216` | Största JSON-brödtext, 1–16777216 byte. Över gränsen ger `413 invalid_object` eller `invalid_event`. |
| `HttpLimits:MaxJsonDepth` | `64` | JSON-djup 1–64. Över gränsen ger `400` med operationens valideringskod. |
| `HttpLimits:MaxStringLength` | `65536` | 1–1048576 tecken per JSON-sträng eller fältnamn. Över gränsen ger `400`. |
| `HttpLimits:MaxCollectionSize` | `1024` | 1–10000 poster per JSON-objekt eller array. Över gränsen ger `400`. |
| `HttpLimits:TimeoutSeconds` | `30` | Begäranstimeout 1–300 sekunder. Över gränsen ger `408 internal`. |
| `urls` eller `ASPNETCORE_URLS` | `http://127.0.0.1:5080` | Standardbindningen är loopback. Exponering är ett separat driftbeslut. |

Samtliga HTTP-gränser läses från `HttpLimits` vid start och används både av Kestrel, den strikta JSON-läsaren
och timeout-middleware. Ogiltiga värden stoppar starten med `VDO_CONFIG_HTTP_LIMIT_INVALID`. Skrivbegäranden
kräver `application/json` och UTF-8; annan medietyp ger `415 unsupported_media_type`. Avbrytelsetoken förs
vidare till registret. Loggarna innehåller operationsnamn, objekt-ID, status och huvudsekvens, men inte
brödtext, dokumentbytes, nyckelmaterial eller signaturer. Felssvar innehåller aldrig stackspår, filsökvägar,
anslutningssträngar, privata nycklar eller signaturbytes.

### Privat nyckelfil

Den lokala filprofilen är avsedd för syntetiska prov, inte som produktionsförvaring:

```json
{
  "format": "vdo-service-private-key-v1",
  "suite": "ecdsa-secp256r1-sha256",
  "key_id": "vdo-key:SYNTHETIC",
  "public_key": "SYNTHETIC-PUBLIC-KEY",
  "private_key": "SYNTHETIC-PRIVATE-KEY"
}
```

Samtliga fält är obligatoriska. Exportnyckeln måste finnas i tillitsarkivet med rollen `exporter`.
Minnesregistrets nyckel måste finnas med rollen `register` och exakt konfigurerat nät. Samma regel gäller
PostgreSQL och Fabric. Fabric-klientens privata identitetsnyckel är en separat fil och läggs inte i tillitsarkivet.
Saknade, oläsbara eller inkonsekventa filer stoppar starten med en stabil `VDO_CONFIG_*`-kod.

## 5. Adapterval och fail-fast

Alla fyra konfigurationsvalen är inkopplade genom samma registreringsgräns:

- `memory` är omedelbart `final`, men ger bara en syntetisk testgaranti och ingen beständighet.
- `postgresql` använder den uttryckligt konfigurerade lokala databasen. Migration är en separat
  administratörsåtgärd enligt `docs/drift/postgresql.md`; tjänsten migrerar inte tyst vid start.
  `final` betyder committad serialiserbar transaktion i samma auktoritativa databas.
- `fabric` kräver ett explicit gatewayval och alla kanal-, paket-, policy- och identitetsinställningar ovan.
  `simulator` använder den processinterna deterministiska `SimulatedFabricGateway`. Den skapar syntetiska
  X.509-identiteter vid start, öppnar ingen socket och är inte beständig. Den modellerar endorsering, MVCC,
  validerade block och kvitton men är inte bevis för ett verkligt Fabric-näts beteende. `grpc` använder
  `FabricGrpcGateway` mot den uttryckligen konfigurerade lokala gatewayen. Konstruktionen gör ingen nätverksanslutning;
  först en registeråtgärd kommunicerar med gatewayen. Livevalet tillåter bara `localhost`, `127.0.0.1` eller `::1`,
  kräver matchande certifikat/privat nyckel och har ingen extern standardendpoint. Slutgiltighet betyder där ett
  validerat committat block på rätt kanal enligt den konfigurerade Fabric-policyn.
- `scootercoin` har ett explicit `Backend`-val. `simulator` är standard och använder den oförändrade
  processinterna `scootercoin-simnet`-simulatorn utan socket eller beständighet. `rpc` skapar i stället
  `ScooterCoinRpcChain` mot den ordnade, uttryckligen konfigurerade nodlistan. Starten kontrollerar kedja,
  genesis, plånbok och tillgängligt finansieringsutflöde innan HTTP börjar ta emot anrop. Objekt-, idempotens-
  och replaystate ligger fortfarande i tjänsteprocessens minne; RPC-valet gör inte tjänstens eget state beständigt.
  `final` kräver konfigurerat bekräftelsedjup och nodkvorum och kan bli `reorged`. Exporten hämtar det lagrade
  slutkvittot för varje händelse i historikordning. Kvittosamlingen beskriver historiska observationer, inte en
  kontroll av aktuell bästa kedja. Ett senare reorg kan alltså inte upptäckas av en isolerad offlinekontroll.

När `postgresql` är vald kan den separata ankarruntime:n aktiveras med
`Register:PostgreSql:Anchoring:Enabled=true`. Den läser oförankrade SQL-händelser i global ordning, bygger en
Merkle-batch och skickar exakt en transaktion per batch. `simulator` är dess standardbackend, men hela funktionen
är avstängt som standard. `rpc` använder endast den explicit konfigurerade `Register:ScooterCoinRpc`-profilen med
befintliga kedje-, genesis-, plånboks-, kvorum- och timeoutkontroller. Det finns ingen automatisk fallback.

Ankarnyckeln är avsiktligt separat från SQL-kvittosigneringsnyckeln. Den läses från
`Register:PostgreSql:Anchoring:PrivateKeyPath` och måste ha rollen `register` för exakt vald kedje i tillitsarkivet.
Exporten innehåller bara finala batchankare. Offlinekontrollen visar batchrotens inkludering vid exporttiden, inte
aktuell bästa kedja eller ägande. Kraschåterställning, reorg/drop, kostnad och migrationskrav beskrivs i
[PostgreSQL-batchankring](postgresql-ankring.md). Ogiltiga värden stoppas med stabila
`VDO_CONFIG_POSTGRESQL_ANCHORING_*`-koder utan nätverksfallback.

Ett okänt värde ger:

```text
VDO_CONFIG_REGISTER_ADAPTER_UNKNOWN
```

Saknade obligatoriska inställningar eller ogiltiga adaptervärden stoppar också starten med en stabil
`VDO_CONFIG_*`-kod. För Fabric används bland annat `VDO_CONFIG_FABRIC_SETTING_REQUIRED`,
`VDO_CONFIG_FABRIC_SETTING_INVALID`, `VDO_CONFIG_FABRIC_GATEWAY_UNKNOWN`,
`VDO_CONFIG_FABRIC_ENDPOINT_INVALID`, `VDO_CONFIG_FABRIC_OPTION_INVALID` och
`VDO_CONFIG_FABRIC_IDENTITY_INVALID`. För ScooterCoin används `VDO_CONFIG_SCOOTERCOIN_BACKEND_UNKNOWN` samt
`VDO_CONFIG_SCOOTERCOIN_RPC_NODES_REQUIRED`, `NODES_INVALID`, `NODE_INVALID`, `NODE_URL_INVALID`,
`ADDRESS_NOT_ALLOWED`, `CHAIN_NOT_ALLOWED`, `MAINNET_DISABLED`, `SETTING_REQUIRED`, `SETTING_INVALID`,
`OPTION_INVALID`, `OPTIONS_INVALID`, `CHAIN_MISMATCH`, `GENESIS_MISMATCH`, `WALLET_MISSING`, `WALLET_LOCKED`,
`WALLET_UNAVAILABLE` och `NODES_UNAVAILABLE`; samtliga har prefixet `VDO_CONFIG_SCOOTERCOIN_RPC_` där suffixet
visas ovan. Det finns ingen fallback till minne, från `grpc` till simulatorn eller från `rpc` till simulatorn.
En installation har alltid exakt en aktiv
adapter, och `GET /v1/register` visar dess bindning och finalitetsregel. Inga anslutningssträngar eller
lösenord ska commitas.

### RPC-bibliotekets flernodsprofil (P09e) och tjänstevalet (P09f)

`Vdo.Register.ScooterCoin.Node` byggs med en ordnad `ScooterCoinRpcOptions.Nodes`-lista. P09f binder samma profil
i `Vdo.Service` när `Register:ScooterCoin:Backend=rpc`; standardvalet `simulator` anropar fortfarande ingen nod.
En anropande värd kan också skapa biblioteksobjektet uttryckligen med motsvarande nycklar:

| Nyckel | Regel |
|---|---|
| `Register:ScooterCoinRpc:Nodes:{index}:Alias` | Obligatoriskt, unikt och högst 64 tecken. Indexordningen är failoverordningen. |
| `Register:ScooterCoinRpc:Nodes:{index}:RpcUrl` | Egen absolut HTTP(S)-URL per nod, utan userinfo. Samma loopback-/privat-IP-spärr som tidigare gäller. |
| `Register:ScooterCoinRpc:Nodes:{index}:CredentialsReference` | Obligatorisk opek referens till värdens hemlighetshanterare. Biblioteket läser inte referensen självt. |
| `Register:ScooterCoinRpc:Nodes:{index}:RpcUser` / `Password` | Värden som värden hämtar via referensen och sätter i minnet. De ska inte lagras i repots konfigurationsfiler. |
| `Register:ScooterCoinRpc:Nodes:{index}:Wallet` | Plånbok för nodens wallet-endpoint. `getwalletinfo` måste bekräfta samma namn och ett upplåst tillstånd vid start. |
| `Register:ScooterCoinRpc:ExpectedChainName` / `ExpectedGenesisHash` | Obligatorisk förväntad kedja och genesis. Samtliga noder kontrolleras vid start. |
| `Register:ScooterCoinRpc:RequiredAgreementNodes` | Valfritt kvorum, minst 1 och högst antalet noder. Utan nyckeln krävs samtliga noder som kan svara på höjdkontrollen; minst ett svar krävs alltid. |

Den gamla formen `RpcUrl` + `RpcUser` + `Password` direkt på `ScooterCoinRpcOptions` fungerar oförändrad som en enda
nod med alias `primary`. Blanda inte den formen med `Nodes`. Varje idempotent läsning gör högst
`MaxReadRetries + 1` försök per nod och varje nod ingår högst en gång i operationens failovervarv. En sändning görs
högst en gång per nod och inskick; efter tvetydigt transportfel slås txid:t upp innan exakt samma råa transaktion får
skickas till nästa nod. En ny ankare skapas inte vid omkörningen. En transaktion som noden bara känner från ett
övergivet block räknas inte som känd och sänds om oförändrad.

Startfel vid olika kedja eller genesis har koderna `VDO_SCOOTERCOIN_CHAIN_MISMATCH` respektive
`VDO_SCOOTERCOIN_GENESIS_MISMATCH`. Vid slutlighetskontrollen måste blockhashen på ankarhöjden uppfylla kvorumsregeln.
Otillräckligt antal svar ger `pending` och `VDO_SCOOTERCOIN_AGREEMENT_QUORUM_UNAVAILABLE`; olika hashar ger `pending`
och `VDO_SCOOTERCOIN_NODE_DISAGREEMENT`. Diagnostiken läses via `LastDiagnosticCode` och `GetNodeHealth()`, inte genom
ett ändrat kvittoformat. Hälsoraderna innehåller endast alias, status och säker kod, aldrig URL, användarnamn,
lösenord eller credentials-referens. Enskilda noder kan dessutom markeras `VDO_SCOOTERCOIN_NODE_UNAVAILABLE` eller
`VDO_SCOOTERCOIN_NODE_LAGGING`. Med tjänstens RPC-backend visar anonym `GET /health` dessutom `height`, `lag`,
`reachable` och `agreement_state` per alias. En otillgänglig eller avvikande nod gör hälsans övergripande status
`degraded`; inga URL:er eller hemligheter ingår. Saknad respektive låst plånbok stoppar starten med
`VDO_CONFIG_SCOOTERCOIN_RPC_WALLET_MISSING` respektive `VDO_CONFIG_SCOOTERCOIN_RPC_WALLET_LOCKED`.

## 6. Utvecklarautentisering och Production

Schemat `VdoDevelopment` kontrollerar endast en lokal syntetisk header. Det ger ingen verklig identitet,
tenant eller rollbehörighet. Om `ASPNETCORE_ENVIRONMENT` är `Production` vägrar tjänsten att starta med:

```text
VDO_CONFIG_DEV_AUTH_PRODUCTION
```

Detta är avsiktligt. En produktionsväg kräver ett separat godkänt beslut och en ny implementation bakom
autentiseringsgränsen, inte en konfigurationsflagga som återaktiverar utvecklingsschemat.

## 7. Verifiering

Från repots rot:

```powershell
dotnet test tests/Vdo.Service.Tests/Vdo.Service.Tests.csproj --configuration Release
dotnet test --configuration Release
```

Testsuiten använder nygenererade syntetiska nycklar och tillfälliga filer. Den omfattar skriv- och
läsflöden, idempotens, verklig konkurrens, återkallelse, icke-finala kvitton, negativa signatur- och
tillitsfall, problem details, adapterfel och Production-spärren. En deterministisk adversariell svit kör
malformerade, överstora och icke-kanoniska begäranden mot samtliga v1-vägar med minne samt ScooterCoin- och
Fabric-simulatorerna. Varje avvisad skrivning kontrolleras mot huvud och historik före/efter, och tjänstens
hälsa kontrolleras efteråt. Sviten provar även nyckelroller, giltighetstider, sekvens-/huvudkonflikter,
säkra timeout- och undantagssvar samt varje konfigurerbar HTTP-gräns. P06 körs som separat barnprocess efter
att testvärden har stoppats; för PostgreSQL stoppas och tas även det tillfälliga klustret bort före
verifieringen. Ett intakt HTTP-exporterat PostgreSQL-bevis ska då ge `VALID_AS_EXPORTED`, medan en
manipulerad kopia ska misslyckas. PostgreSQL-flödet använder ett eget tillfälligt lokalt kluster när
`initdb` och `pg_ctl` finns; annars markeras det som skippat med instruktion om `VDO_PG_BIN`.
Fabric-flödet använder alltid den processinterna simulatorn i standardsviten och kräver varken Docker eller ett
live-nät. Det omfattar HTTP issue/transfer/export, stabila startfel och den oförändrade registerkonformanssviten
mot tjänstens egen adaptersättning (`Adapter=FabricService`). Ett separat startprov registrerar den levande
gRPC-gatewayen med en nygenererad syntetisk loopbackidentitet utan att göra något nätverksanrop.
ScooterCoin-simulatorns HTTP-export omfattar issue och två överlåtelser och verifieras med det verkliga P06-CLI:t
som barnprocess efter att testvärden och därmed simulatorn stoppats. Ett intakt bevis ger `VALID_AS_EXPORTED` och
en kontrollerad objektutgångslänk för varje transfer. En om-signerad kopia utan mellankvittot ger
`receipt_event_mismatch`, slutkod 22. P09f:s RPC-tjänstetester använder uteslutande processinterna JSON-RPC-handlers.
De omfattar HTTP issue/transfer/export, pending till final, failover, tvist, hälsa utan hemligheter, samtliga
startfel och den oförändrade registerkonformanssviten (`Adapter=ScooterCoinRpcService`). Det separata livetestet
`Service_rpc_backend_reaches_depth_and_export_verifies_with_real_offline_cli` kräver `KraverScooterCoinNod` och
skippar utan dess miljövariabler; det har inte körts i detta paket. CLI:ts nuvarande ScooterCoin-profil är
simulatorbunden, så ett framtida verkligt regtestresultat får inte antas från fake-testerna. P09:s återställnings-
och reorgacceptans lämnas till sitt eget paket; offlineprofilen påstår inte att dessa onlineegenskaper har bevisats.

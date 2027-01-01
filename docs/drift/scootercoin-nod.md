---
title: "ScooterCoin-nod via JSON-RPC"
date: 2026-12-08
status: "Lokal regtestprofil; verklig nod kräver uttrycklig opt-in"
---

# ScooterCoin-nod via JSON-RPC

## Syfte och gränser

`Vdo.Register.ScooterCoin.Node` implementerar `ScooterCoinRpcChain : IScooterCoinChain` för en lokal
ScooterCoin Core 0.20.1-nod med Bitcoin-Core-0.20-formad JSON-RPC över HTTP. Implementationen skapar
inte något beroende från kärnan eller offline-CLI:t till en nod. ScooterCoin-källkod kopieras inte in och
ändras inte.

Den verkliga nodvägen stödjer **endast `vdo-scootercoin-anchor-v1`**. Noden skapar en transaktion med en
`OP_RETURN`/nulldata-output som innehåller exakt samma commitmentbytes som P09:s simulatorankare. En
transaktion byggs eller tolkas aldrig av RPC-klienten: skapande, finansiering, signering och avkodning görs
av noden. Den separata offlineverifieraren har en egen beviscodec och används inte av RPC-klientens
skrivväg.

`vdo-scootercoin-transfer-v1` med simulatorns `simkey:`-objektutgångar är inte aktiverat mot en verklig
nod. Sådana byggbegäranden nekas med `policy_denied`. Konformanssviten `Adapter=ScooterCoinRpcFake`
kör däremot hela registret genom RPC-klientens HTTP-/läs-/skrivväg mot en falsk nod runt simulatorn;
dess objektbyggare är uttryckligen testkod och inte en påstådd mainnet- eller regtestimplementation.

Inget huvudnät, publikt testnät, explorer, börs eller staking används. Inga riktiga adresser, nycklar,
avgifter eller medel finns i repot.

## Konfiguration

Anroparen skapar `ScooterCoinRpcOptions` och startar klienten med
`ScooterCoinRpcChain.CreateAsync`. Starten är asynkron eftersom kedja och genesis måste kontrolleras
innan ett objekt returneras.

| Egenskap | Standard/regel |
|---|---|
| `RpcUrl` | Ennodsvägen: absolut HTTP(S)-URL utan inbäddade uppgifter. Loopback, `localhost` eller privat IP krävs som standard. |
| `RpcUser`, `Password` | Ennodsvägen: obligatoriska värden från anroparen. Biblioteket läser aldrig filer eller miljövariabler självt. |
| `Nodes` | P09e:s ordnad flernodslista. Varje post har unikt `Alias`, egen `RpcUrl`, `RpcUser`, `Password` och en obligatorisk `CredentialsReference` som anroparens hemlighetshanterare förstår. Ennodsvägen används när listan är tom och beter sig oförändrat. |
| `ExpectedChainName` | Måste exakt matcha `getblockchaininfo.chain` på samtliga noder. Live-provet använder `regtest`. |
| `ExpectedGenesisHash` | 32 byte hex. Jämförs med `getblockhash 0` på samtliga noder; avvikande eller oenig genesis vägras. |
| `RequiredConfirmationDepth` | Minst 1. `final` kräver detta djup på aktiv kedja och tillräcklig nodöverensstämmelse. |
| `RequiredAgreementNodes` | Valfritt kvorum. Utan värde måste alla noder som kan svara på höjdkontrollen vara överens; minst en måste svara. |
| `WalletName` | Standard `vdo-regtest`. Plånboks-RPC använder `/wallet/<namn>`. |
| `MaxAnchorFee` | Hårt tak i nodens myntenhet per finansierad ankartansaktion. Över taket avbryts före sändning. |
| `AllowMainNet` | `false`. Endast `regtest` eller `test` tillåts då. Huvudnät ger `policy_denied`. |
| `AllowPublicRpcUrl` | `false`. Publik IP och icke-lokala DNS-namn vägras före HTTP-anrop. |
| `MaxNulldataBytes` | 80 och högst 80. Commitment som överskrider gränsen nekas. |
| `RequestTimeout` | 10 sekunder per försök. |
| RPC-svarsgräns | Högst 1 MiB per svar. Svar med annat numeriskt id än anropet och HTTP-omdirigeringar avvisas. |
| `MaxReadRetries` | 2, högst 5 per nod. Gäller endast idempotenta läsningar; därefter provas nästa nod högst en gång. |
| `RetryDelay` | 100 millisekunder mellan läs-omkörningar på samma nod. |

`AllowMainNet=true` och `AllowPublicRpcUrl=true` är separata, medvetna säkerhetsväxlar, inte en
rekommendation. Repots förbud mot huvudnät gäller oavsett växlarnas existens. En framtida
huvudnätsprövning kräver det separata, uttryckliga beslut som arkitekturen anger.

Lösenordet används endast för HTTP Basic Authorization. Det skrivs inte till logg, RPC-text ingår inte i
publika undantag och URL:er med userinfo nekas. Testet kontrollerar infångade loggar och undantag mot
syntetiska hemligheter.

## Säker skrivning och finalitet

1. Samtliga konfigurerade noder verifieras på samma förväntade kedjenamn och genesis innan klienten skapas.
2. `createrawtransaction` får finansierings-outpointen och en dataoutput med commitmentet.
3. `fundrawtransaction` med `changePosition=0` finansierar och lägger växel i nodens egen plånbok.
4. Avgiften i svaret jämförs med `MaxAnchorFee`. En transaktion över taket överges utan sändning.
5. `signrawtransactionwithwallet` måste ge `complete=true`.
6. `decoderawtransaction` används före sändning. Exakt två outputs krävs: växel på index 0 och exakt en
   nulldata-output med exakt det förväntade commitmentet på index 1. Annars skickas inget.
7. `sendrawtransaction` anropas högst en gång per nod och inskick. Vid transporttimeout eller 5xx slås det redan
   avkodade txid:t först upp med `getrawtransaction`. En känd transaktion behandlas som accepterad. Om den är okänd får
   exakt samma råa transaktion skickas till nästa nod; txid:t är därför oförändrat och ingen ny förankring byggs.
   Om ingen nod kan ta emot eller bekräfta transaktionen returneras `register_unavailable`.
   Känd betyder att transaktionen finns i mempoolen eller i ett block på den aktiva kedjan, kontrollerat med
   `getblockheader` och `getblockhash` på blockets höjd. En nod med `txindex=1` fortsätter att lämna ut en
   transaktion ur ett övergivet block; det räknas inte som känt. Efter en omorganisering sänds därför samma råa
   transaktion om vid nästa inskick och kan brytas på nytt med samma txid.
8. Ett kvitto är `pending` tills konfigurerat djup uppnåtts. `GetTransaction` kontrollerar även
   `getblockhash` på inspelad höjd. Djupet beräknas som aktiv tipphöjd minus ankarhöjd plus ett; ett uppblåst
   `confirmations`-värde från en nod räcker därför inte. Vid det konfigurerade djupet måste tillräckligt många noder enligt
   `RequiredAgreementNodes` returnera samma hash. En tvist eller otillräckliga svar ger `pending` och stabil
   diagnostik, aldrig ett slutligt kvitto. Om hashen ändrats eller blocket rapporterar negativa bekräftelser blir
   observationen `reorged` med djup 0. Om transaktionen i stället är tillbaka i mempoolen utan blockhash blir
   den `pending` med djup 0.

`ScooterCoinAnchor.RefreshReceipt` uppdaterar ett befintligt ankarkvitto efter nya block utan att skapa
eller skicka en ny transaktion. Mempool- och reorgkvitton innehåller inga gamla block- eller Merkle-referenser.
Om samma txid senare bekräftas i ett nytt block hämtas beviset därifrån. En okänd/borttagen transaktion ger
`transaction_dropped`. Om ett tidigare `final` kvitto inte längre har konfigurerat aktivt djup ger omprövningen
felet `reorged` i stället för att tyst nedgradera den gamla finaliteten.

## RPC-mappning som implementerats

| Klientoperation | JSON-RPC | Kommentar |
|---|---|---|
| Start | `getblockchaininfo`, `getblockhash 0` | Kedjenamn, mainnetspärr och genesisbindning på samtliga noder. |
| Bygg ankare | `createrawtransaction` | Inputs och commitment som `data`; ingen lokal raw-codec. |
| Finansiera | `fundrawtransaction` | Nodens växel, `changePosition=0`; avgiftstak kontrolleras. |
| Signera | `signrawtransactionwithwallet` | Kräver komplett signering. |
| Kontrollera före sändning | `decoderawtransaction` | Txid, exakt nulldata-payload och outputindex. |
| Skicka | `sendrawtransaction` | Högst en gång per nod och inskick, alltid med samma råa transaktion/txid. |
| Timeoutuppföljning | `getrawtransaction` | Txid-uppslag före eventuell sändning på nästa nod. |
| Redan känd före sändning | `getrawtransaction`, `getblockheader`, `getblockhash` | Endast mempool eller block på aktiv kedja räknas; övergivet block ger omsändning. |
| Transaktionsstatus | `getrawtransaction verbose`, `getblockheader verbose`, `getblockhash höjd` | Mempool, aktivt block, djup, reorg och nodkvorum på ankarhöjden. |
| Header | `getblockheader verbose` | Version, föregående hash, Merkle-rot, tid och höjd. |
| Merklebevis | `gettxoutproof`, `verifytxoutproof` | Nodens svar kontrolleras och bevisets gren/index extraheras lokalt. |
| Ospenderad output | `gettxout` | Inkluderar mempool i aktiv kedja. |
| Kedjetipp | `getblockcount`, `getbestblockhash`, `getblockheader` | Samma observerade tipp krävs; inkonsekvens ger begränsad omkörning. |
| Live-val av finansiering | `listunspent` | Endast explicit regtestsvit. |
| Live-brytning | `getnewaddress`, `generatetoaddress` | Endast explicit regtestsvit; adress finns enbart vid körning. |
| Live-offlineunderlag | `getblockheader verbose=false` | Fullständig rå header med PoW-del, stake-outpoint och signatur infångas före den fristående kontrollen. |

## Feltaxonomi

| Nodtillstånd | Stabil registerkod |
|---|---|
| Nod nås inte, timeout eller trasigt svar | `register_unavailable` |
| Uppvärmning, RPC `-28` | `register_unavailable` |
| Låst plånbok, RPC `-13` | `policy_denied` |
| Otillräckliga medel, RPC `-4`/`-6` | `policy_denied` |
| Avgift över taket | `policy_denied` |
| Fel kedja/genesis eller mainnet utan tillåtelse | `policy_denied` |
| Okänd transaktion/block, RPC `-5` | `not_found` i direkt anrop eller `null` i kedjeobservation |
| Tidigare skickad ankartansaktion är okänd vid kvittouppslag | `transaction_dropped` |
| Tidigare `final` ankarkvitto förlorar aktivt djup vid `RefreshReceipt` | `reorged` |
| Pruned/otillgänglig data, RPC `-1` | `register_unavailable` |
| Ogiltig transaktion, RPC `-8` vid sändning | `ChainSubmissionStatus.Invalid` |
| Mempool-/UTXO-konflikt, RPC `-25`/`-26` | `ChainSubmissionStatus.Conflicting` |
| Redan känd, RPC `-27` | `ChainSubmissionStatus.AlreadyKnown` |

RPC-meddelanden och nodtext exponeras inte i dessa fel.

P09e tillför följande separata diagnostik via `LastDiagnosticCode` och `GetNodeHealth()`:

| Kod | Betydelse |
|---|---|
| `VDO_SCOOTERCOIN_CHAIN_MISMATCH` | Flernodsstarten stoppas eftersom kedjenamnet avviker eller skiljer sig mellan noder. |
| `VDO_SCOOTERCOIN_GENESIS_MISMATCH` | Flernodsstarten stoppas eftersom genesis avviker eller skiljer sig mellan noder. |
| `VDO_SCOOTERCOIN_NODE_UNAVAILABLE` | En aliasnamngiven nod är otillgänglig, eller samtliga noder är otillgängliga för operationen. |
| `VDO_SCOOTERCOIN_NODE_LAGGING` | Noden kan inte svara på ankarhöjden och räknas inte som svarande i den kontrollen. |
| `VDO_SCOOTERCOIN_NODE_DISAGREEMENT` | Blockhashen på ankarhöjden uppfyller inte överensstämmelseregeln; observationen är `pending`. |
| `VDO_SCOOTERCOIN_AGREEMENT_QUORUM_UNAVAILABLE` | Färre noder än det konfigurerade kvorumet kan svara; observationen är `pending`. |

Hälsosvaret innehåller bara konfigurerat alias, status och diagnostikkod. URL, userinfo, användarnamn, lösenord och
credentials-referenser ingår inte. Diagnostiken är inte ett nytt fält i det versionsstyrda kvittot.

## Offlinekontroll och oförändrat kvittoformat

`ScooterCoinRpcReceiptVerifier.VerifyAnchor` kontrollerar utan nätverk:

- kvittohash, protokoll, roll, slutstatus och minst det deklarerade bekräftelsedjupet;
- rå transaktions txid, exakt två outputs, nollvärd nulldata-output med commitmentet samt positiv växel;
- Merkle-gren mot headerns Merkle-rot, högst 20 nivåer och ett icke-negativt index som förbrukas helt;
  entydiga dubbletter av mål-txid avvisas medan giltig duplicate-last på udda nivåer tillåts;
- blockhash, version, föregående block, Merkle-rot och tid mot kvittot.

Den råa ScooterCoin-headern har variabel längd. Byte 0–79 är den vanliga PoW-delen med `version`,
`hashPrevBlock`, `hashMerkleRoot`, `nTime`, `nBits` och `nNonce` vid offset 0, 4, 36, 68, 72 respektive 76.
Därefter följer `prevoutStake` som 36 byte (32 byte txid och 4 byte index) och `vchBlockSig` som en
kanonisk CompactSize-längd följd av signaturen. En tom signatur ger 117 byte för en PoW-header. Parsern
avvisar trunkering, efterskräp, icke-kanonisk CompactSize och signaturer över 64 KiB. Blockhashen är omvänd
dubbel-SHA-256 över **endast byte 0–79**, aldrig över stake-outpointen eller signaturen.

`gettxoutproof` tolkas med samma headerparser. Därefter följer transaktionsantalet som ett 32-bitars
little-endian-fält, hashvektorn och flaggbitarna. Partial-Merkle-trädet traverseras från rätt rothöjd, måste
innehålla mål-txid exakt en gång och måste ge headerns Merkle-rot. Den beräknade blockhashen måste även vara
samma som den blockhash som anroparen bad om.

Kvittots befintliga `block_header`-fält är oförändrat ett metadataobjekt med `version`,
`previous_block_hash`, `merkle_root`, `time` och `height`; det innehåller varken råa 80 byte eller den
fullständiga utökade headern. `GetRawBlockHeader` lämnar den fullständiga råa headern som separat indata till
nodverifieraren, som själv extraherar de 80 hashbara byten. Därmed fungerar den befintliga verifieraren utan
ändring i `src/Vdo.Cli`, inga nya serialiserade kvittofält behövs och `vdo-scootercoin-anchor-v1` bumpas inte.
Kvittot ensamt är fortfarande inte ett fullständigt regtestheaderbevis; båda indata behövs. Att lagra eller
kontrollera stake-fälten i CLI:ts egen profil vore en separat, versionshanterad förbättring och ingår inte här.

## Exakt körning av det frivilliga live-provet

Förbered en **lokal** ScooterCoin Core 0.20.1-regtestnod med RPC på loopback och en separat syntetisk
plånbok med namnet `vdo-regtest`. Plånboken måste ha minst en regtest-UTXO. Använd nodens egna lokala
kommandon för att skapa plånboken och regtestmedel; inga kommandon i detta steg körs av testsviten mot
någon annan miljö.

Sätt hemligheterna endast i operatörens aktuella process. Värdena nedan är platshållare, inte exempel på
riktiga konton:

```powershell
$env:VERIK_SCOOTERCOIN_RPC_URL = '<lokal-regtest-rpc-url>'
$env:VERIK_SCOOTERCOIN_RPC_USER = '<syntetiskt-regtest-konto>'
$env:VERIK_SCOOTERCOIN_RPC_PASSWORD = '<lösenord-från-lokal-hemlighetshanterare>'
dotnet test tests/Vdo.Register.ScooterCoin.Node.Tests/Vdo.Register.ScooterCoin.Node.Tests.csproj --configuration Release --filter "KraverScooterCoinNod=true"
Remove-Item Env:VERIK_SCOOTERCOIN_RPC_URL
Remove-Item Env:VERIK_SCOOTERCOIN_RPC_USER
Remove-Item Env:VERIK_SCOOTERCOIN_RPC_PASSWORD
```

Testet har ett dynamiskt xUnit-testfall. Det rapporteras **SKIPPED**, aldrig godkänt, om någon av de tre
miljövariablerna saknas eller om noden inte rapporterar `chain=regtest`. Om konfigurationen finns men
noden är otillgänglig får testet inte bli ett tyst skip. Vid körning väljer det en plånboks-UTXO, skapar ett
syntetiskt ankare, bryter två regtestblock, uppdaterar kvittot och kontrollerar kvitto samt infångad header
utan ytterligare nodanrop i verifieringssteget.

Den vanliga lokala CI-grinden behöver ingen ny växel: projektet ingår i `Vdo.slnx`, falsk-nod-testerna
körs och live-testet redovisas som överhoppat. Kör aldrig live-filtret utan operatörens uttryckliga
regtestförberedelse.

## Mätta antaganden mot verklig nod

Operatörens mätning 2026-12-08 använde en lokal ScooterCoin Core 0.20.1-regtestnod. Statusen nedan gäller
endast de faktiskt observerade anropen och den syntetiska kedjan; falsk-nod-sviten är inte bevis för någon av
punkterna.

| Nr | Status | Mätt resultat och kvarvarande gräns |
|---|---|---|
| 1 | **CONFIRMED** | De lyckade anropens svarsfält matchade de använda Bitcoin-0.20-formerna genom finansiering, signering, sändning och blockuppslag. Oanvända felkoder bekräftas inte; den låsta plånbokens `-13` återstår uttryckligen i punkt 3. |
| 2 | **CONFIRMED** | `fundrawtransaction` accepterade `changePosition=0`, returnerade ett läsbart `fee` och den finansierade transaktionen kunde signeras och sändas. Avgiftstakets gränsbeteende har inte separatmätts. |
| 3 | **STILL OPEN** | `createwallet` och plånboks-URL:en `/wallet/<namn>` fungerade för de använda anropen. En låst plånboks faktiska `-13`-svar har inte mätts. |
| 4 | **STILL OPEN** | Den syntetiska ankartansaktionen med exakt en nulldata-output accepterades. Policygränser för andra nulldata-storlekar har inte mätts. |
| 5 | **CONFIRMED** | `getrawtransaction <txid> false <blockhash>` returnerade råtransaktionen utan extra index. Bekräftelsen gäller detta blockuppslag; klientens separata timeout-/mempoolgren har inte mätts och påstås inte här. |
| 6 | **CONFIRMED** | `gettxoutproof` fungerade utan extra index när blockhash angavs, `verifytxoutproof` returnerade txid:t och den uppmätta flaggbitspackningen gav rätt gren, index och Merkle-rot i den lokala parsern. |
| 7 | **FALSIFIED** | Den råa headern är inte 80 byte. Mätt PoW-header var 117 byte: 80 hashbara byte, 36 byte stake-outpoint och en nollbyte för tom signatur. PoS-signaturen gör längden variabel. Displayhashen är omvänd dubbel-SHA-256 över endast de första 80 byten. |
| 8 | **STILL OPEN** | Bindningen för legacy- respektive segwittransaktioner från plånboken har inte jämförts. |
| 9 | **STILL OPEN** | `getblockhash` på höjd användes, men reorg på aktiv kedja och ändrad hash på gammal höjd har inte framkallats och observerats. |
| 10 | **CONFIRMED** | `listunspent`, `getnewaddress` och `generatetoaddress` fungerade; 110 regtestblock genererades i mätningen. |

Efter mätningen återstår alltså den låsta plånbokens `-13`, nulldata-storlekarnas policygränser,
legacy/segwit-bindningen och reorgbeteendet på aktiv kedja. Live-testet är fortfarande frivilligt och ska
återköras av operatören; testsviten kontaktar aldrig någon nod själv utan opt-in.

## Tolkningar

1. **Nodstyrd raw-transaktion:** RPC-klientens create/fund/sign/decode/send-väg bygger eller parsar aldrig
   raw-transaktioner. Den separata offlinecodecsyftet är enbart fristående beviskontroll.
2. **Avgiftstak:** Taket gäller nodens rapporterade totala avgift för den finansierade ankartansaktionen,
   inte en uppskattad feerate. Överskridande innebär att transaktionen överges före sändning.
3. **Timeout:** Ett känt txid efter timeout räknas som accepterat eftersom noden redan kan ha tagit emot
   transaktionen. Om uppslaget inte hittar txid:t får samma råa transaktion provas på nästa nod. Efter det begränsade
   varvet ger ett fortfarande okänt eller obekräftat txid `register_unavailable`; klienten bygger aldrig om ankaret.
4. **Reorg:** Ett tidigare `final` kvitto är en observation vid exporttiden. Ändrad blockhash på höjden ger
   statusen `reorged` i en vanlig registerobservation, inte ett påstående om evig finalitet. En uttrycklig
   omprövning av ett slutligt ankare genom `RefreshReceipt` ger i stället den stabila felkoden `reorged`.
5. **Objektutgångar:** Verklig nod stödjer i detta paket bara hashankare. RPC-konformansen för transfer är
   en simulatorbaserad klientväg och inget bevis för att `simkey:`-script fungerar på ScooterCoin.
6. **Separat header:** Den fullständiga utökade råa headern är nödvändig kompletterande indata för nodens
   offlinekontroll eftersom den befintliga version 1-kvittostrukturen inte innehåller `bits`, `nonce`,
   stake-outpoint eller signatur. Verifieraren använder bara de första 80 byten till blockhashen.
7. **Hemligheter:** Biblioteket tar emot uppgifter från anroparen. Endast det frivilliga live-testet läser de
   tre namngivna miljövariablerna; testdata och loggar innehåller inga sparade lösenord.

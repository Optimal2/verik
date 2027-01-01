---
title: "Offlineverifiering med vdo"
date: 2026-12-08
status: "Implementerade lokala profiler för minne, PostgreSQL, Fabric och ScooterCoin-simulatorn"
---

# Offlineverifiering med `vdo`

## Syfte och garanti

`vdo verify` kontrollerar ett exporterat `vdo-proof-v1` utan tjänst, registerprocess eller nätverk.
Kontrollen omfattar strikt JSON och formatversioner, objekt-, händelse-, kvitto- och bevis-hashar,
historikuppspelning, samtliga signaturer, nyckelroller och nycklarnas giltighet vid respektive
händelsetid. Kvittots signerade detaljer och registerbindning kontrolleras dessutom mot profilen
`vdo-memory-register-v1`, `vdo-sql-register-v1`, `vdo-fabric-chaincode-v1`,
`vdo-scootercoin-anchor-v1` eller `vdo-scootercoin-transfer-v1`.

Ett godkänt resultat betyder **inte** att objektet är aktuellt giltigt nu. Kontrollen visar endast att
beviset var internt och kryptografiskt giltigt som det exporterades. Sanningen i verksamhetsclaims eller
i ett externt original bedöms inte.

Verifieraren läser både `vdo-trust-archive-v1` och `vdo-trust-archive-v2`. V2 har det obligatoriska, nullbara
nyckelfältet `compromised_from`: händelser vid och efter tidpunkten avvisas, medan tidigare händelser behåller sin
historiska giltighet om det vanliga giltighetsintervallet också är uppfyllt. En roterad utfärdarefterträdare vid
revoke kräver en uttrycklig `successor`-kedja i arkivet. Saknad historisk nyckel rapporteras med nyckel-ID och
händelseindex i verifieringsresultatets `detail`. Rotation, arkivuppdatering, kompromisshantering och det offline
fristående kommandot `trust-entry` beskrivs i [nyckelrotation och kompromettering](nyckelrotation.md).

## Köra verktyget

Från repots rot:

```text
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- verify <bevis.vdo-proof.json> --trust <tillitsarkiv.json> [--payload <originalfil>] [--msp <fabric-msp-arkiv.json>] [--json] [--lang en|sv]
```

Exempel mot de medföljande, helt syntetiska vektorerna:

```text
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- verify test-vectors/offline/active.vdo-proof.json --trust test-vectors/offline/trust-archive.json --payload test-vectors/offline/payload.bin
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- verify test-vectors/offline/postgresql/postgresql.vdo-proof.json --trust test-vectors/offline/postgresql/trust-archive.json
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- verify test-vectors/offline/fabric/fabric.vdo-proof.json --trust test-vectors/offline/fabric/trust-archive.json --msp test-vectors/offline/fabric/msp-archive.json
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- verify test-vectors/offline/scootercoin/scootercoin.vdo-proof.json --trust test-vectors/offline/scootercoin/trust-archive.json
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- verify test-vectors/offline/scootercoin/anchor.vdo-proof.json --trust test-vectors/offline/scootercoin/trust-archive.json
```

Efter `dotnet build src/Vdo.Cli/Vdo.Cli.csproj --configuration Release` kan samma kontroll köras utan
`dotnet run`:

```text
dotnet src/Vdo.Cli/bin/Release/net10.0/Vdo.Cli.dll verify test-vectors/offline/active.vdo-proof.json --trust test-vectors/offline/trust-archive.json --payload test-vectors/offline/payload.bin --json
```

Standardutskriften är en svensk rapport med objekt-ID, huvudsekvens, huvudets händelsehash, tillstånd och
exporttid. Med `--lang en` blir etiketter, resultatbeskrivningar och felbeskrivningar engelska; `--lang sv` behåller
svenska. Samma val finns på både `verify` och `trust-entry`. Miljövariabeln `VDO_LANG=en` eller `VDO_LANG=sv` väljer
språk när flaggan saknas. Prioriteten är `--lang` före `VDO_LANG` före standardspråket svenska. Ett ogiltigt eller
upprepat språkval ger `invalid_arguments` med oförändrad slutkod 2.

`--json` ger i stället samma resultat i ett stabilt JSON-objekt på standardutmatningen. JSON-innehåll och fältnamn är
byteidentiska oavsett språkval, inklusive läsbara meddelandefält; språkvalet påverkar endast den mänskläsbarda
textutskriften. Resultatkoder, stabila felkoder och slutkoder ändras aldrig av språket.
`current_register_state_checked` är alltid `false`. Misslyckade kontroller har `result: "INVALID"` och
innehåller aldrig `VALID_AS_EXPORTED`; metadata från ett misslyckat bevis godkänns inte delvis och
utelämnas därför.

För Fabric är `--msp` obligatorisk och anger uttryckligen ett separat `vdo-fabric-msp-trust-v1`-arkiv.
Flaggan får inte användas för andra profiler. Ett saknat argument ger `invalid_arguments`; en angiven men
oläsbar fil ger `input_unavailable`. Vid lyckad Fabric-kontroll innehåller JSON-fältet `fabric_guarantee`
och textutskriften exakt P08:s dokumenterade garanti, utan något tillagt påstående om organisationernas
oberoende eller registrets aktuella tillstånd.

För ScooterCoin innehåller ett lyckat JSON-resultat `anchor_checks`, med en post per ScooterCoin-kvitto.
Varje post anger händelsehash, sekvens, protokoll och följande kontroller:

- `commitment_matches`: transaktionens data- eller objektutgång binder rätt händelsehash, objekt och mottagare.
- `inclusion_path_valid`: `true` när Merkle-grenen verifierats, annars strängen `not_present` när materialet
  inte finns. Värdet `false` returneras aldrig som ett godkänt delresultat; en bruten gren avvisar beviset.
- `header_hash_valid`: `true` när blockheaderns hash och höjd verifierats, annars `not_present`.
- `previous_output_link_valid`: `true` för issue som kedjans start och för varje transfer när föregående
  objektutgång finns med och utgiftslänken kontrollerats. Värdet är `not_present` för ett ankare samt för en
  transfer i ett äldre bevis som bara innehåller huvudkvittot.
- `depth_declared`: de signerade värdena `confirmation_depth` och `required_confirmation_depth`. De är deklarationer
  vid exporttiden, inte en oberoende mätning av nuvarande djup.

`current_best_chain_checked` är `false` för ScooterCoin. För andra registerprofiler är `anchor_checks` en tom lista
och `current_best_chain_checked` är `null`. Vid ett misslyckande är `anchor_checks` `null`, eftersom inga delresultat
från det misslyckade beviset redovisas.

## Resultat och slutkoder

`VALID_AS_EXPORTED` är det enda godkända resultatet och den enda verifieringskörning som ger slutkod 0.
Alla andra resultat är `INVALID` med exakt en stabil felkod. Protokollfelkoderna återanvänds oförändrade
från arkitekturen. De CLI-specifika koderna täcker kommandorad, filåtkomst och externt original.

| Slutkod | Felkod | Betydelse |
|---:|---|---|
| 0 | — | `VALID_AS_EXPORTED`: alla begärda offlinekontroller lyckades. |
| 2 | `invalid_arguments` | Kommando, obligatoriskt argument eller flagga är ogiltig. |
| 3 | `input_unavailable` | Bevis, tillitsarkiv, MSP-arkiv eller originalfil saknas eller kan inte läsas. |
| 4 | `input_too_large` | Bevis-JSON överstiger 16 MiB eller tillits-/MSP-arkivet 1 MiB. |
| 10 | `invalid_object` | Objekt, bevis, tillitsarkiv, MSP-arkiv eller kvitto har ogiltig struktur/hash. |
| 11 | `invalid_event` | Historik, händelsehash, ägarkedja eller huvud är ogiltigt. |
| 12 | `invalid_signature` | Signatur, nyckelbindning, roll, nät eller policytid är ogiltig. Okänt tillitsankare ingår här. |
| 13 | `not_final` | Slutligt auktoritativt kvitto för exporthuvudet saknas. |
| 14 | `unsupported_version` | Format-, arkiv- eller kvittoprotokollversion stöds inte. |
| 15 | `unsupported_algorithm` | Hash- eller signaturalgoritm stöds inte. |
| 16 | `wrong_owner` | En överlåtelse använder fel historisk innehavare. |
| 17 | `revoked` | Ett registerfel av typen återkallad har förhindrat godkännande. Ett korrekt bevis med `state: "revoked"` ger i stället slutkod 0. |
| 18 | `stale_head` | En händelse pekar på ett föråldrat huvud. |
| 19 | `conflicting_transfer` | En konkurrerande överlåtelse förhindrar entydig historik. |
| 20 | `payload_mismatch` | Originalfilens storlek/hash matchar inte, eller fil angavs för ett objekt utan payload. |
| 21 | `invalid_anchor_commitment` | ScooterCoin-transaktionens åtagande eller objektutgång matchar inte händelse, objekt, mottagare eller föregående objektutgång. |
| 22 | `receipt_event_mismatch` | ScooterCoin-kvittot pekar på fel objekt, händelsehash eller sekvens, bryter objektets registerbindning, eller så saknas ett mellankvitto, är ordningen fel eller finns en dubblett i en komplett kvittokedja. |
| 23 | `invalid_anchor_inclusion` | Merkle-grenen bevisar inte transaktionens inkludering i headerns Merkle-rot. |
| 24 | `invalid_anchor_header` | Omberäknad blockheaderhash eller headerhöjd matchar inte blockreferensen. |
| 25 | `malformed_anchor_receipt` | ScooterCoin-detaljer saknas, har fel typ, okända fält, ogiltig kanonisk transaktion eller oförenliga finalitetsvärden. |
| 27 | `policy_denied` | Fabric-kvittots deklarerade organisationer uppfyller inte MSP-arkivets uttryckliga endorsement- eller commit-policy. |
| 70 | `internal` | Oväntat internt fel. Inga interna undantag eller stackspår skrivs ut. |

En kontroll är allt-eller-inget. Det finns ingen fallback till osäker, delvis eller varningsbaserad
verifiering. En läsbar JSON-fil som innehåller ogiltiga värden ger motsvarande formatkod, inte
`input_unavailable`.

## Resursgränser och kanonisk inläsning

De deterministiska gränserna nedan kontrolleras före signaturverifiering. De hindrar att en angripare använder
mycket djupa eller onödigt stora JSON-strukturer för att förbruka oproportionerligt minne och CPU. En väggklocka
är ingen del av protokollresultatet; den fasta mutationssviten kontrollerar dessutom att varje mutant avslutas inom
fem sekunder och 128 MiB allokering på testtråden.

| Resurs | Gräns | Resultat vid överskridande |
|---|---:|---|
| Bevis-JSON | 16 MiB | `input_too_large`, slutkod 4. |
| Tillits- eller MSP-arkiv | 1 MiB | `input_too_large`, slutkod 4. |
| JSON-djup i bevis | 64 nivåer | `invalid_object`, slutkod 10. |
| JSON-sträng eller fältnamn i bevis | 65 536 UTF-16-kodenheter | `invalid_object`, slutkod 10. |
| Element i en JSON-array | 10 000 | `invalid_object`, slutkod 10. |
| Historikhändelser | 1–10 000 | `invalid_event`, slutkod 11. |
| Kvitton i bevis | 1–256 | `invalid_object`, slutkod 10. |
| Signaturer per händelse | 1–16 | `invalid_event`, slutkod 11. |
| `reason.text` | 1 024 UTF-16-kodenheter | `invalid_event`, slutkod 11. |

Tillitsarkivets egen v1-läsare behåller sin strängare gräns på 32 nivåer. En extern originalfil läses som en ström
efter exakt storlekskontroll och omfattas därför inte av JSON-gränserna.

En inläst bevisfil behöver **inte** vara seriellt kanonisk. JSON-fältordning och blanksteg ändrar inte de kanoniska
RFC 8785-bytes som hashas: enbart omordnade fält eller ändrade blanksteg i en annars intakt guldvektor ger därför
`VALID_AS_EXPORTED`. Mutationssviten bevisar detta uttryckligen och kräver för varje godkänd mutant att dess
kanoniska UTF-8-bytes är exakt samma som guldvektorns.

Dubblettfält, BOM, ensamma surrogat och okända schemafält avvisas. Protokollfältens heltal måste dessutom använda
kanonisk heltalstoken; exempelvis `1.0` och `1e0` avvisas även om generell JCS-kanonisering skulle ge samma tal.
Text normaliseras inte mellan NFC, NFD eller kompatibilitetsformer. Sådana ändringar är nya signerade värden och gör en
annars intakt guldvektor ogiltig. Att ett godkänt resultat bara får motsvara samma kanoniska värde förhindrar att en
icke-kanonisk eller manipulerad representation godkänns av misstag.

### Adversariell provning

`tests/Vdo.Cli.Tests/AdversarialInputTests.cs` muterar samtliga åtta giltiga offlineguldvektorer med fasta frön.
Sviten omfattar byteflippningar, trunkering vid varje strukturgräns, dubblettfält, omordning, blanksteg och talformer,
Unicode-varianter och ensamma surrogat, överstora strängar/arrayer/djup, fel typer, okända fält, utbytta kvitton och
händelser, uppspelade händelser samt blandade registerprofiler. Minimiregressionerna för sträng-, array- och
djupgränserna ligger under `test-vectors/offline/adversarial/`.

Den snabba sviten ingår i `scripts/local-ci.ps1 -Snabb` och ska ta under 60 sekunder. En större fast frösvepning är
uttryckligen opt-in med traitet `KraverAdversarialSweep=true`:

```text
dotnet test tests/Vdo.Cli.Tests/Vdo.Cli.Tests.csproj --configuration Release --filter "FullyQualifiedName~AdversarialInputTests&KraverAdversarialSweep=true"
```

Samma svepning kan aktiveras i hela CI-grinden med `pwsh -NoProfile -File scripts/local-ci.ps1 -Snabb
-MedAdversarialSweep`. Inga mutanter använder nätverk, externa register eller lagrade privata nycklar.

Den oberoende Python-verifieraren i `tools/pyverify` är ett separat opt-in-steg. Den implementeras från den
[normativa engelska formatspecifikationen](../en/spec/vdo-proof-v1.md) och kör samtliga committade offlinevektorer:

```text
pwsh -NoProfile -File scripts/local-ci.ps1 -Snabb -MedPyVerify
python -m pytest tools/pyverify -q -p no:cacheprovider
```

CI-steget kräver Python 3.11+, `cryptography` och `pytest`. Om något av dem saknas skrivs tydligt att sviten hoppats
över och inte räknas som godkänd. Standardgrinden utan `-MedPyVerify` är oförändrad.

## Historiskt giltigt och aktuellt tillstånd

Varje godkänd rapport visar:

> Beviset gäller historiken vid exporttiden. Nuvarande registertillstånd har inte kontrollerats.

Ett gammalt bevis ger därför samma historiska resultat även om registret senare har fått nya händelser.
För att avgöra aktuell ägare eller status krävs en separat onlinekontroll mot det auktoritativa registret;
det gör inte detta verktyg.

Ett korrekt bevis för ett återkallat objekt kan vara `VALID_AS_EXPORTED` med `state: "revoked"`. Det betyder
att den exporterade återkallelshistoriken är giltig, inte att objektet får användas vidare. Rapporten visar
uttryckligen att resultatet inte är ett godkännande för fortsatt användning.

## Externt original

När `--payload` anges måste objektet innehålla en payload-bindning. Filens exakta byteantal och SHA-256-hash
jämförs med bindningen; innehållet normaliseras inte. Att utelämna `--payload` är tillåtet och kontrollerar
då endast beviset. Att ange en fil för objekt med `payload: null`, en fil med fel storlek eller en fil med
fel innehåll ger `payload_mismatch`.

## Registerkvitton i denna version

CLI:t har fem slutna detaljprofiler. Ett kvitto från varje annat track eller en okänd protokollversion avvisas
med `unsupported_version`; enbart en giltig kvittosignatur räcker inte för att hoppa över adapterkontrollen.

| Track och protokoll | Adaptertypade kontroller | Vad profilen bevisar och inte bevisar |
|---|---|---|
| `memory`, `vdo-memory-register-v1` | `test_only: true`, positivt säkert heltal i `register_sequence` samt strikt ökande händelse- och registersekvenser. | Bevisar den syntetiska minnesadapterns exporterade historik. Det är inte bevis för varaktig lagring, en driftmiljö eller en extern registeroperatör. |
| `postgresql`, `vdo-sql-register-v1` | Objektets registerbindning måste ha samma track, protokoll och kanoniska nät-UUID. Kvittot måste vara `authoritative` och `final`. `details` måste vara exakt `{"isolation":"serializable"}` utan extra fält. | Bevisar att den betrodda registeroperatören signerat att huvudet observerats efter en serialiserbar, committad SQL-skrivning. Det bevisar inte decentraliserad konsensus, oberoende flerpartsverifiering eller skydd mot en administratör som ersätter både databas och signeringsnyckel. |
| `fabric`, `vdo-fabric-chaincode-v1` | Det explicit valda MSP-arkivet binder kanal, genesis, chaincode och paket samt exakta certifikat och deras giltighet vid observationstiden. P08-verifieraren omberäknar blockhash, kräver exakt en matchande `VALID`-transaktion och kontrollerar endorsement- och commit-signaturer samt båda organisationpolicynas minimikrav. | **Verifierat att transaktionen är VALID i det hashbundna blocket och att de konfigurerade MSP-attesterna är giltiga. Organisationernas oberoende har inte bedömts.** Profilen bevisar inte aktuellt registertillstånd, att organisationerna är oberoende eller att verksamhetsclaims och off-chain-original är sanna. |
| `scootercoin`, `vdo-scootercoin-anchor-v1` | Rollen är `anchor`. Den kanoniska råtransaktionen och txid omberäknas. Exakt en `OP_RETURN`-utgång på index 1 måste innehålla `vdo-scootercoin-anchor-v1`, nollbyte och den avsedda händelsehashens 32 byte. Nät och genesis måste vara simulatorns fasta `scootercoin-simnet`-värden. | Bevisar hashåtagandet som exporterat, inte ägare, auktoritativt register eller klientvaliderad överlåtelse. |
| `scootercoin`, `vdo-scootercoin-transfer-v1` | Rollen är `authoritative`, status `final`, outputindex 0 och värde 1. Objektscriptet binder objekt-ID, händelsehash och härledd mottagare; exakt en objektutgång för objektet får finnas. En komplett export har exakt ett kvitto per händelse i historikordning och varje transfer måste spendera föregående objektutgång. | Bevisar de exporterade objektutgångarnas händelse-, ägar- och utgiftsbindning. Ett äldre bevis med enbart huvudkvittot är fortsatt giltigt som v1 men bevisar inte hela UTXO-linjen; `previous_output_link_valid` visar då `not_present`. |

För ScooterCoin kontrolleras även kanoniska lower-case-hashar, blockhöjd, blockhash genom omberäkning av den
signerade headern samt Merkle-gren och transaktionsindex mot headerns Merkle-rot när dessa uppgifter finns.
`confirmation_depth >= required_confirmation_depth >= 1` krävs för `final`; för `reorged` krävs observerat djup 0.
En post utan blockmaterial kan fortfarande vara `VALID_AS_EXPORTED` för de kontroller som faktiskt kunnat köras,
men både JSON och text anger då `not_present`. Det saknas ingen dold fallback till nod, nätverk eller simulator.

För samtliga profiler kontrollerar P01/P02 dessutom `object_id`, `event_hash` och `sequence` mot samma
händelse i historiken, UTC-tiden `observed_at`, kvittots hash samt registersignaturen och dess tillitsbindning.
För PostgreSQL kontrolleras även att nätet är ett UUID i kanonisk D-form. En ogiltig eller ofullständig
post, ett manipulerat fält eller en avsiktligt om-signerad men felaktig SQL-detalj ger alltid ett enda
`INVALID`-resultat med icke-noll slutkod. Inga huvud- eller objektuppgifter från det misslyckade beviset
redovisas som ett delgodkännande.

För Fabric ger ett MSP-arkiv vars kanal/genesis inte matchar objektets registerbindning `invalid_signature`.
Ett strukturellt ogiltigt arkiv ger `invalid_object`, och en okänd arkivversion ger `unsupported_version`.
En deklarerad organisationuppsättning som inte uppfyller arkivets policy ger `policy_denied`. Övriga
avvisade Fabric-bevis, inklusive ändrade om-signerade blockuppgifter eller ogiltiga MSP-signaturer, ger
`invalid_object`. Inga kontroller görs mot peer, orderer, Gateway eller någon annan nätverksendpoint.

Ett godkänt ScooterCoin-resultat bevisar att åtagandet var internt giltigt och inkluderat som exporterat när
Merkle-material finns. Det bevisar **inte** att blocket ligger på den aktuella bästa kedjan, att blockets
föregångarkedja till genesis finns med eller att registrets tillstånd är aktuellt. Bekräftelsedjup och observerad
kedjetopp är signerade exportdeklarationer. Endast en onlineomprövning kan avgöra senare reorg eller aktuell
finalitet. Textutskriften skiljer uttryckligen hashkvitto, auktoritativt register och klientvaliderad transfer.

PostgreSQL-guldvektorerna ligger under `test-vectors/offline/postgresql/`. De skapas av den verkliga
adaptern mot ett tillfälligt isolerat kluster med syntetiska nycklar. Reproduktionstestet kör om
`initdb` och `pg_ctl` finns och markeras annars som överhoppat med en orsak som anger `VDO_PG_BIN`.
Verifikationen av de committerade vektorerna kräver varken PostgreSQL-binärer, databas eller nätverk.
CLI:ts produktionsassembly har ingen referens till Npgsql eller `Vdo.Register.PostgreSql`.

ScooterCoin-guldvektorerna ligger under `test-vectors/offline/scootercoin/`. Huvudvektorn skapas av den verkliga
`ScooterCoinRegister`-adaptern och den deterministiska simulatorn med issue och två överlåtelser, fasta syntetiska
Ed25519-frön märkta `SYNTHETIC-TEST-ONLY:p06d`, fasta objekt-/bevis-ID:n, blocktider och observationstider.
Ankarvektorn lägger till ett separat syntetiskt `OP_RETURN`-kvitto. En särskild kompatibilitetsvektor innehåller
endast huvudkvittot. Negativa vektorer om-signerar avsiktligt både registerkvitto och bevis där det behövs, så att
respektive profilkontroll och inte bara den gemensamma hashkontrollen testas. De omfattar även saknat mellankvitto,
fel kvittoordning, dubblett och kvitto för ett annat objekt. Privata nycklar lagras inte.

Fabric-guldvektorerna ligger under `test-vectors/offline/fabric/`. Huvudvektorn skapas av den verkliga
`FabricRegister`-adaptern mot en deterministisk in-process-gateway med ett syntetiskt issue. Ed25519-nycklar
härleds vid testkörning från etiketter märkta `SYNTHETIC-TEST-ONLY:p08b`; P-256-identiteter, certifikat och
ECDSA-signaturer skapas deterministiskt vid samma körning. Inga privata nycklar lagras. Negativa vektorer
omfattar manipulerad händelse, ett om-signerat kvitto med fel blockhash, fel kanal i MSP-arkivet och en
om-signerad transaktion som bara har en av två policykrävda endorser. Testerna täcker även utelämnad och
saknad MSP-fil. Generering och verifiering kräver varken Docker, Fabric-nät, certifikattjänst eller nätverk.

Återgenerera avsiktligt från repots rot i PowerShell 7:

```powershell
$env:VDO_WRITE_OFFLINE_VECTORS = "1"
dotnet test tests/Vdo.Cli.Tests/Vdo.Cli.Tests.csproj --configuration Release --filter "FullyQualifiedName~ScooterCoin_vectors_are_reproducible"
dotnet test tests/Vdo.Cli.Tests/Vdo.Cli.Tests.csproj --configuration Release --filter "FullyQualifiedName~Fabric_vectors_are_reproducible"
Remove-Item Env:VDO_WRITE_OFFLINE_VECTORS
```

Kör endast ett genereringstest åt gången när filer skrivs, inte samtidigt med andra testklasser. Utan
miljövariabeln skriver testen inget utan jämför varje committerad fil byte för byte med en ny generering.
Verifiering av ScooterCoin-vektorerna kräver ingen simulatorprocess eller nod. CLI:ts produktionsassembly har
ingen referens till `Vdo.Register.ScooterCoin` eller `ScooterCoinSim`; de kanoniska v1-algoritmerna kontrolleras
mot simulatorn genom de reproducerbara vektorerna. Fabric-profilen återanvänder däremot P08:s publika
`FabricReceiptVerifier` direkt, utan att anropa dess Gateway- eller gRPC-klient.

### Komplett ScooterCoin-linje i exporten

ScooterCoin-kvittot har tillräckliga fält för simulatorns offlineinkludering: `raw_transaction`, `txid`,
`output_index`, `block_header`, `block_hash`, `block_height`, `merkle_branch` och `merkle_index`. Tjänsten lägger
därför de redan lagrade kvittona för samtliga exporterade händelser i det befintliga `receipts`-fältet. Inga nya
kvittofält eller nya formatversioner har införts.

När minst två auktoritativa transferkvitton finns måste de täcka hela historiken från sekvens 0 genom exporthuvudet,
utan luckor, dubbletter eller omordning. Varje transfer spenderar då den föregående händelsens objektutgång och
rapporten visar `previous_output_link_valid: true`. Strukturella brott ger `receipt_event_mismatch`, slutkod 22.
En trasig transaktionslänk mellan intakta intilliggande kvitton ger i stället `invalid_anchor_commitment`, slutkod 21.

Ett befintligt v1-bevis med bara ett huvudkvitto behåller sin tidigare verifieringsväg och kan fortfarande ge
`VALID_AS_EXPORTED`. För en senare transfer visas då `previous_output_link_valid: "not_present"`; verktyget påstår
inte att den länk som saknas har verifierats.

## Tolkningar

1. Arkitekturen anger inga numeriska slutkoder. Tabellen ovan fryser därför P06:s lokala avbildning utan att
   ändra protokollets felkoder eller det enda lyckade resultatvärdet.
2. Misslyckad verifiering returnerar inga huvud- eller objektuppgifter som skulle kunna uppfattas som ett
   delgodkännande. Den obligatoriska texten om att aktuellt registertillstånd inte kontrollerats finns även
   i felrapporter.
3. Den första adapterprofilen är minne eftersom P06:s guldvektorer kommer från P04:s minnesfixtur. P06b
   lägger till PostgreSQL och P06d simulatorns två ScooterCoin-protokoll. P08b lägger till Fabric med det
   separata, obligatoriska MSP-arkivet. Dispatch är fortsatt stängd för samtliga okända tracks och versioner.
4. En extern originalfil har ingen separat storlekskvot utöver objektets signerade `size_bytes`. Storleken
   kontrolleras före hashning och filen läses som en ström.
5. Tillitsarkivets version rapporteras vid lyckad kontroll. Beständig rollback-detektion mellan separata
   CLI-körningar ingår inte; användaren väljer uttryckligen arkivfil med `--trust` vid varje körning.
6. Testvektorernas privata nycklar lagras inte. Generatorn härleder deterministiska Ed25519-frön märkta
   `SYNTHETIC-TEST-ONLY` vid testkörning och bygger om identiska publika bevis och tillitsarkiv.
7. SQL-profilen kontrollerar den signerade isoleringsdeklarationen offline; den kan inte i efterhand mäta
   databasens faktiska transaktionsisolering. Garantin är därför uttryckligen operatörsberoende.

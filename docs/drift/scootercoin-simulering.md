---
title: "ScooterCoin-simulering: modell och gränser"
date: 2026-12-08
status: "Lokal testsimulator för P09"
---

# ScooterCoin-simulering: modell och gränser

## Syfte och säkerhetsgräns

`deploy/local/scootercoin-sim` innehåller en fristående C#-simulator för P09:s adaptertester. Den kör endast i testprocessen och använder enbart syntetiska värden. Den läser inga externa kedjerepositorier och har ingen kod för nätverk, noder, explorers, börser eller staking. Ett test som granskar källfilerna stoppar användning av `System.Net`, `HttpClient` och `Socket`.

Kedjan skapas med det obligatoriska kedje-id:t `scootercoin-simnet`; varje annat värde avvisas. Genesisblocket och dess hash är deterministiska. Simulerade utgångar betalas till scriptetiketter med prefixet `simkey:` så att de inte kan misstas för riktiga adresser.

## Transaktions- och UTXO-modell

En transaktion har inputs som refererar till `txid:index` och outputs med syntetiskt värde och script. Txid är dubbel-SHA-256 av transaktionens kanoniska binära representation. Genesis skapar en fast syntetisk utgång på 1 000 000 enheter till `simkey:genesis`.

Det finns två outputtyper:

- `simkey:<namn>` är en spenderbar utgång till en syntetisk nyckelidentifierare.
- `OP_RETURN` har värdet noll, bär högst det konfigurerade antalet databytes och tas aldrig upp i UTXO-mängden. Gränsen är 80 byte om inget annat anges. En transaktion får ha högst en sådan output.

Spenderade outputs tas bort och nya spenderbara outputs läggs till när en gren blir aktiv. Summan av inputvärden måste vara exakt lika med summan av outputvärden. Det finns därför ingen dold avgift och ingen automatisk växel. En obekräftad transaktion måste spendera en redan befintlig aktiv UTXO; kedjade obekräftade barn tillåts inte.

Mempoolen är sorterad på txid. En ny transaktion som använder samma outpoint som en mempool- eller aktiv kedjetransaktion avvisas som `Conflicting` och anger den andra txid:n. Den förlorande transaktionen infogas inte i mempoolen. En ogiltig input eller obalanserad transaktion avvisas som `Invalid`.

## Block, hash och Merkle-bevis

Blockheadern innehåller version, föregående blockhash, Merkle-rot, tid och höjd. Dess hash är dubbel-SHA-256 av headerns kanoniska bytes. Tiden är ett heltal som testet anger vid varje blockproduktion; simulatorn läser aldrig klockan.

Merkle-trädet kombinerar txid-par med dubbel-SHA-256. Det sista elementet dupliceras på nivåer med udda antal, på samma sätt som i Bitcoins Merkle-konstruktion. `MerkleTree.CreateBranch` skapar en gren och `MerkleTree.Verify` kontrollerar fristående `(txid, gren, index, rot)`. Grenen får ha högst 20 nivåer, motsvarande simulatorns gräns på en miljon transaktioner, och indexet måste vara icke-negativt och helt förbrukat efter sista nivån. Ett tomt block har den syntetiska Merkle-roten med 32 nollbyte.

`Block.GetMerkleBranch` hämtar grenen för en transaktion i blocket. Detta räcker för P09:s ankarkvitto med rå transaktion, txid, outputindex, header, blockhash, höjd, gren och observerat djup.

## Determinism, grenar och omorganisation

`ProduceBlock` producerar ett block på aktuellt tips med aktuell mempool. `ProduceBlockOn` är testkroken för en uttrycklig vald förälder och transaktionsmängd. `ReorganizeTip` bygger ovanpå dessa primitiv: den överger ett valt antal tipblock, skapar en strikt längre tom konkurrentgren och kan uttryckligen återlägga de bortkopplade transaktionerna i mempoolen. Parametern `remineReturnedTransactions` bryter dem därefter i ett nytt block med nästa angivna tid. `DropTransaction` glömmer en inaktiv eller obekräftad transaktion utan att radera dess historiska block och provar därmed en transaktion som aldrig kommer tillbaka. Samma tillstånd, transaktioner och tider ger samma bytes och hashar. Det finns ingen dold slump, brytning eller bakgrundstråd.

Alla kända grenar sparas. En konkurrerande gren blir aktiv endast när dess höjd är strikt större än det nuvarande tipset; lika längd ändrar inte valet. Modellen använder alltså blockantal, inte ackumulerat chainwork eller proof-of-stake-vikt.

Vid byte rapporterar `ReorganizationReport` gemensam förfader, bortkopplade och anslutna block, deras transaktioner samt hela UTXO-mängden efter bytet. Bekräftelsedjupet är `tips höjd - transaktionsblockets höjd + 1`. En transaktion som endast finns på en bortkopplad gren får status `Reorged` och djup noll. Den generella `ProduceBlockOn` återlägger inte automatiskt bortkopplade transaktioner. Det sker endast när testet uttryckligen väljer det genom `ReorganizeTip`; återläggningen skapar ingen ny transaktion och ändrar inte txid.

## Snapshot och återställning

`CreateSnapshot` serialiserar kedje-id, datastorleksgräns, samtliga block och grenar, aktivt tips samt mempoolen till ett versionsmärkt, kanoniskt binärformat. Block sorteras på höjd och hash och mempoolen på txid. `SimulatedChain.Restore` läser endast de givna bytesen, bygger om och validerar grenarna, UTXO och mempool samt avvisar efterhängda bytes eller icke-kanonisk ordning.

Att återställa samma snapshot två gånger ger samma tips, UTXO-mängd, kända transaktioner och snapshotbytes. Återställningen producerar varken block eller transaktioner. Filhantering lämnas till det test som uttryckligen vill spara bytesen.

## Medvetna förenklingar jämfört med en verklig UTXO-PoS-kedja

1. **Ingen konsensus- eller nätverksmodell.** Inga peers, meddelanden, fördröjningar, sybiler, validerare, staking, slashing eller chainwork simuleras. Längsta höjd vinner.
2. **Inga signaturer eller låsscript.** `simkey:` anger endast avsedd mottagare. En input kontrollerar inte nyckelägande eller signatur. Externa VDO-signaturer måste verifieras av P01/P02 och P09, inte av denna kedjesimulering.
3. **Fast genesis och ingen coinbase.** Block efter genesis behöver ingen belöningstransaktion och får vara tomma. Inga nya medel skapas genom blockproduktion.
4. **Exakt värdebalans.** Det finns inga avgifter, avgiftsmarknad, prioritet eller automatisk växel. Alla belopp är betydelselösa syntetiska heltal.
5. **Begränsad mempool.** Obekräftade barn och ersättningstransaktioner saknas i den vanliga inskickningsvägen. Konflikter avvisas direkt. Bortkopplade transaktioner återinsätts bara genom det uttryckliga reorgtestet; de som är ogiltiga på den nya grenen eller uttryckligen borttagna behålls inte.
6. **Förenklad tid och blockpolicy.** Testet väljer varje tidsstämpel. Det finns ingen median-tid-regel, svårighetsjustering, blockvikt eller verklig nodversion.
7. **Förenklad serialisering.** Formatet är kanoniskt och hashbundet men inte ScooterCoins eller Bitcoins wire-format. Hashbyteordning reverseras inte för visning. Snapshot är simulatorns eget format, inte en nod- eller plånboksbackup.
8. **Begränsade scripts.** Endast syntetisk nyckelutgång och en `OP_RETURN` per transaktion finns. Ingen plånbokskryptering, descriptor, stakingutgång eller adresskodning ingår.
9. **Ingen beständighet eller plånbok.** Allt finns i minnet tills anroparen sparar ett snapshot. Privata nycklar, explorerindex och automatiska tillgångsöverföringar finns inte.

Dessa förenklingar är avsiktliga. Simulatorn kan pröva P09:s bindning mellan objektutgång, transaktion, Merkle-bevis, kvitto, reorg och återställning, men kan inte användas som bevis för att en riktig ScooterCoin-nod har samma policy, konsensus eller driftsegenskaper.

## P09-adapterns användning av simulatorn

`Vdo.Register.ScooterCoin` innehåller två uttryckligen åtskilda protokoll. `ScooterCoinAnchor` implementerar `vdo-scootercoin-anchor-v1` för huvudhashar från ett annat auktoritativt register. `ScooterCoinRegister` implementerar `vdo-scootercoin-transfer-v1` och registerkontraktets åtta operationer med klientvaliderade objektutgångar. Båda använder kedjan endast genom `IScooterCoinChain`. `SimulatedScooterCoinChain` är den enda implementationen här och sköter omvandlingen till simulatorns publika API.

Adaptern har en liten syntetisk finansieringsutgång som utgångspunkt. Varje skrivning återför den oförändrade eller minskade syntetiska värderestsen till `simkey:vdo-register-funding`. Objektutgången har det separata, betydelselösa värdet 1 och scriptet `simkey:vdo1_<objekt-id>_<händelsehash>_<mottagarnyckel>`. Mottagarnyckeln är den base64url-del av `key_id` som följer `vdo-key:`. Mottagare och operation binds dessutom av händelsehashen och den externa signerade historiken, inte av något monetärt belopp. Revoke skapar en terminal markerad objektutgång; det är varken en betalning eller en förbränning av valuta.

En ankartansaktion har en vanlig syntetisk restutgång på index 0 och en `OP_RETURN` på index 1. Databytesen är ASCII för `vdo-scootercoin-anchor-v1\0` följt av de 32 råa hashbytesen. Kvittots `details` innehåller kedje-id, genesishash, rå transaktion, txid, outputindex, blockheader, blockhash, blockhöjd, Merkle-gren och transaktionsindex, observerat djup, konfigurerat djup samt observerad tipphash. `ScooterCoinReceiptVerifier.VerifyAnchor` kontrollerar dessa bindningar fristående, utan kedjeåtkomst.

För objektutgångar kontrollerar `VerifyTransferHistory` dessutom hela objekt- och händelsehistoriken, aktörssignaturerna via registerkontraktets `ISignatureVerifier`, exakt en objektutgång per transaktion samt att varje transfer eller revoke spenderar föregående objektutgång. Kedjans syntetiska script verifierar inte dessa regler. En förlorande dubbelspend ger `conflicting_transfer` och kan inte ge ett andra aktivt huvud i samma kanoniska historik.

### Bekräftelsedjup och omorganisation

`RequiredConfirmationDepth` måste vara minst 1. En transaktion i mempoolen eller med lägre djup än konfigurationen ger `pending`. Först när det observerade djupet är minst det konfigurerade värdet blir kvittot `final`. Detta är en operationell och probabilistisk observation, inte evig finalitet.

Vid läsning hämtar adaptern transaktionens aktuella status och uppdaterar kvittot. En känd bortkopplad transaktion blir `reorged` med djup 0. En transaktion som återvänt till mempoolen blir i stället `pending`. I båda fallen rensas `block_header`, `block_hash`, `block_height`, `merkle_branch` och `merkle_index`; ett gammalt inclusionsbevis får inte hänga kvar. När samma txid bryts i ett nytt aktivt block hämtas header och Merkle-gren från det blocket. Kvittot blir åter `final` först vid konfigurerat djup. Adaptern skickar aldrig en ersättningstransaktion automatiskt.

Om en transfer försvinner utan en ersättare återgår det kanoniska huvudet till den senaste kända aktiva prefixhändelsen. Om den äldre objektutgången samtidigt är spenderad av en okänd konkurrent returnerar `GetHead` `not_final`; adaptern gissar varken ägare eller vinnare. Ett gammalt exporterat bevis kan fortfarande verifieras historiskt som `VALID_AS_EXPORTED`, medan en ny onlineobservation alltså kan vara `reorged`.

Följande stabila felkoder används vid omprövning:

| Tillstånd | Publik felkod | Beteende |
|---|---|---|
| Transaktionen är okänd för kedjegränssnittet efter att ha skickats, eller har uttryckligen tagits bort från mempool och index. | `transaction_dropped` | Anropet misslyckas direkt och säkert. Ingen evig väntan, gissad återställning eller automatisk ny förankring görs. |
| `ScooterCoinAnchor.RefreshReceipt` anropas med ett tidigare `final` kvitto vars block inte längre ger konfigurerat aktivt djup. | `reorged` | Finaliteten döljs inte genom att kvittot tyst nedgraderas. Den gamla signaturen återanvänds inte som aktuell garanti. |

En första omorganisation av ett ännu inte slutligt ankare ger däremot ett uppdaterat `pending`- eller `reorged`-kvitto och kan återställas enligt ovan. Registrets vanliga `GetReceipt` behåller statusen `reorged` för en känd bortkopplad händelse, så att export stoppas och historiska poster fortfarande kan granskas.

`ScooterCoinReceiptVerifier.VerifyAnchor` har också en överlagring som tar en komplett aktiv headerkedja från genesis. Den gamla fristående kontrollen av transaktion, headerhash och Merkle-gren görs först. Därefter måste kvittots block finnas på rätt höjd i den nya kedjan, vars höjder, föregående hashar och genesis bindas. Ett kvitto mot ett övergivet block avvisas då, medan ett kvitto vars block ligger kvar före omorganisationen fortfarande godkänns. Denna omprövning ändrar inte det befintliga serialiserade kvittoformatet.

### Säker återställning

`ScooterCoinRegister.CreateBackup` exporterar det versionsmärkta logiska indexet `vdo-scootercoin-index-backup-v1`: objekt, händelser, transaktionsbindningar, idempotens och replayordning. Kedjans eget snapshot sparas separat. `ScooterCoinRegister.Restore` läser indexet mot en redan återställd kedja, validerar signaturer, UTXO-linje och kvittoobservationer och skickar aldrig nya transaktioner. Två återställningar av samma index och snapshot ska ge samma huvud, historik och objektutgång utan dubbletter.

### Mappning till en framtida Bitcoin-härledd nod

Gränssnittet är valt så att en framtida nodimplementation kan besvara det med vanliga JSON-RPC-anrop. Denna mappning är endast dokumentation; paketet innehåller och anropar ingen RPC-implementation.

| `IScooterCoinChain` | Framtida nodmappning | Observera |
|---|---|---|
| `SubmitTransaction` | `sendrawtransaction` | Rå transaktion skickas oförändrad i nodens wire-format. Dubbelspend och ogiltig transaktion mappas till säkra registerfel. |
| `GetTransaction` | `getrawtransaction` med verbose-svar | Ger rå transaktion, blockhash och bekräftelser; mempool och inaktiv gren måste särskiljas. |
| `GetBlockHeader` | `getblockheader` med verbose-svar | Version, föregående hash, Merkle-rot, tid och höjd mappas till kedjeheadern. |
| `GetMerkleBranch` | `gettxoutproof` och `verifytxoutproof` | Gren och transaktionsindex tas ur det avkodade beviset; ett lyckat svar ersätter inte lokal rotberäkning. |
| `GetUnspentOutput` | `gettxout` | Returnerar värdet och scriptet endast om outpointen är ospendad i vald aktiv kedja. |
| `GetTip` | `getblockcount` och `getbestblockhash` | Höjd och tipphash måste komma från samma observerade aktiva kedja. |
| Kedje- och genesisbindning | Nodens kedje-id samt `getblockhash 0` | Annat kedje-id än `scootercoin-simnet` kräver en uttrycklig förväntad genesishash. |

Den nuvarande fristående råtransaktionsläsaren använder simulatorns kanoniska testformat, inte en riktig nods wire-format. En framtida nodimplementation behöver därför en granskad codec för det formatet utan att ändra registerkontraktet eller kedjegränssnittets operationer.

### Vad ett ankare bevisar och inte bevisar

Ett verifierat ankare bevisar att den angivna huvudhashen fanns i en viss dataoutput i en transaktion vars txid ingår i blockheaderns Merkle-rot, med det redovisade observerade djupet. Det bevisar inte att SQL- eller Fabric-registret godkände överlåtelsen, vem som äger objektet, att claims är sanna eller att blocket förblir kanoniskt. Rollen är därför alltid `anchor`; den kan inte ensamt fylla kravet på ett auktoritativt huvudkvitto i `vdo-proof-v1`. Registersignaturen och kedjebeviset ska dessutom verifieras som separata lager.

Inga huvudnät, publika testnät, explorers, börser eller stakingtjänster används. Inga riktiga adresser, nycklar, avgifter eller medel ingår. Alla testnycklar och kedjevärden är syntetiska.

## Tolkningar

1. **Objektmarkör:** Scriptetiketten är en klientvaliderad protokollmarkör, inte en adress eller ett betalningsscript. Dess värde 1 är en syntetisk räkneenhet som behövs för simulatorns exakta balans.
2. **Pending-huvud:** En inskickad men ännu inte tillräckligt bekräftad händelse ingår i den observerade historiken med `pending`; den är inte ett slutligt lyckat skrivresultat.
3. **Reorg-prefix:** Endast det kända aktiva prefixet är kanoniskt. Bortkopplade händelser behålls för att deras gamla kvitton ska kunna läsas som `reorged`, inte för att väljas som huvud.
4. **Okänd konkurrent:** Enbart `gettxout` kan inte identifiera en okänd spenderare. Adaptern visar därför `not_final` i stället för att härleda en ägare från otillräckliga uppgifter.
5. **Kvittouppsignering:** Ändrad status, tipphash eller bekräftelsedjup ger ett nytt kvittohashvärde och en ny registersignatur genom `IReceiptSigner`. En oförändrad observation returneras byteidentiskt.
6. **Offlinebevis:** Merkle- och transaktionskontrollen är fristående. Djup och tipp är observationer vid exporttiden och kan inte bevisa framtida kanonicitet offline.
7. **Guldvektorer:** `test-vectors/registers/scootercoin/anchor.json` och `transfer.json` är deterministiska syntetiska kvitton med fasta testvärden, LF och utan BOM. De innehåller inga privata nycklar eller riktiga tillgångar.

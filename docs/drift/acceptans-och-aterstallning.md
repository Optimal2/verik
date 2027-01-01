---
title: "Samlad acceptans och återställningsgrind"
date: 2026-12-08
status: "P11 mot verkliga lokala komponenter"
---

# Samlad acceptans och återställningsgrind

## Syfte och namnavvikelse

P11 bevisar att tjänst, registeradaptrar, backup/restore, replay och offlineverifierare fungerar tillsammans. Testerna använder riktig Kestrel-HTTP på `127.0.0.1`, riktiga registeradaptrar och den verkliga `Vdo.Cli`-processen. Alla nycklar skapas vid testtillfället; all data är syntetisk.

Den samlade acceptansen (P11) ligger under `tests/Vdo.Acceptance.Tests/Samlad/`, i samma testprojekt som kärnacceptansen. Det finns inget andra acceptansprojekt.

## Körning

Från repots rot med PowerShell 7 och pinnad .NET 10 SDK:

```powershell
pwsh -NoProfile -NonInteractive -File scripts/test-local.ps1 -Configuration Release
```

Skriptet anropar först den befintliga grinden med `-Snabb -MedPostgres -MedScooterCoinSim`. Det duplicerar inte CI-stegen. Därefter körs P11-testerna separat i Release med TRX. Den avslutande tabellen kopplar varje rad till test, utfall och eventuell skip-orsak. Slutkoden är icke-noll vid fel, saknat test, avbruten testvärd eller en skip som inte finns i den dokumenterade allow-listan.

PostgreSQL-testerna skapar egna tillfälliga kluster med `initdb` och `pg_ctl`, precis som den befintliga adapterfixturen som den lokala CI-grinden kör. De använder lediga loopbackportar, aldrig port 5432 och aldrig en befintlig server. Restore-raderna kräver dessutom `pg_dump` och `pg_restore`. Ange binärkatalogen vid behov:

```powershell
$env:VDO_PG_BIN = 'C:\Program Files\PostgreSQL\18\bin'
```

Om en nödvändig binär saknas markeras berörda tester som överhoppade med en tydlig orsak och listas i sluttabellen. Sådana skips är **inte** godkända av P11-grinden. Installera binärerna eller sätt `VDO_PG_BIN` och kör om. Simulatorn behöver ingen extern process.

P11-acceptansen kör sina tester seriellt så att många samtidiga `initdb`-/startoperationer inte överbelastar en lokal arbetsmaskin. De icke-förstörande HTTP- och replayklasserna delar dessutom var sitt kluster men skapar alltid separata databaser. Offline- och restoretesterna använder egna kluster eftersom de uttryckligen stoppar eller ersätter dem.

Separat kontroll av den oförändrade CI-grinden:

```powershell
pwsh -NoProfile -File scripts/local-ci.ps1 -Snabb -MedPostgres -MedScooterCoinSim
```

## Matris och test som bevisar raden

| Rad | Test i `Vdo.Acceptance.Tests.Samlad` | Bevisat observerbart utfall |
|---|---|---|
| A-ISSUE | `ServiceMatrixTests.AIssuePostgreSqlServiceIssueIsFinalAndVerifiable` | Riktigt HTTP-issue mot PostgreSQL är `final`, v1, sekvens 0 med verifierad objekt-hash/signatur och historiklängd 1. |
| A-TRANSFER | `ServiceMatrixTests.ATransferPostgreSqlServiceMovesOwnerAndRejectsOldHead` | Transfer är `final`, sekvens 1 och B äger objektet; historiklängd 2 och gammalt huvud ger `conflicting_transfer`. |
| A-EXPORT | `ServiceMatrixTests.AExportPostgreSqlServiceExportsSignedFinalProof` | Tjänstens `vdo-proof-v1` har båda händelserna, huvud 1, slutligt auktoritativt SQL-kvitto och giltig exportsignatur. |
| A-OFFLINE | `OfflineMatrixTests.AOfflineRealCliVerifiesAfterServiceAndPostgreSqlStop` | Kestrel och PostgreSQL stoppas före CLI:t. Slutkod 0, `VALID_AS_EXPORTED`, aktivt huvud 1 och exporttidsvarning; aktuellt register kontrolleras inte. |
| A-TAMPER | `ServiceMatrixTests.ATamperSixRealCliCopiesAreRejectedWithoutChangingOriginal` | Sex separata sabotage av claim, mottagare, föregångare, händelsehash, SQL-kvitto och proof-signatur ger sex icke-noll CLI-resultat utan delgodkännande. Originalet är orört. |
| A-RACE | `ServiceMatrixTests.ARaceTwoRealHttpTransfersHaveExactlyOneWinner` | En barriär släpper två riktiga HTTP-transfers samtidigt. Exakt en vinner, en `conflicting_transfer`, två totala händelser och endast B eller C som huvudägare. |
| A-REVOKE | `ServiceMatrixTests.ARevokePostgreSqlServiceTerminatesHistoryAndExportsRevokedState` | `demo_revoked` ger terminal revoke; senare transfer ger `revoked` och exporten visar `state=revoked`. |
| A-REPLAY | `ReplayTests.AReplayCanonicalExportTwiceInTwoEmptyPostgreSqlDatabasesIsIdentical` | Samma export spelas två gånger i två tomma databaser utan dubletter och med samma hashade slutresultat. |
| A-VERSION | `VersionAndAuditTests.AVersionOlderRealCliRejectsProofV2Fixture` | Den fulla syntetiska `vdo-proof-v2`-fixturen ger CLI-slutkod 14 och `unsupported_version`, utan metadata eller delvis acceptans. |
| A-RESTORE | `ReplayAndRestoreTests.ARestoreBackupIntoEmptyInstancePreservesHeadAndIdempotency` | Backup tas, källklustret tas ur drift och en tom instans återställs. Objekt-, händelse-, huvud- och kvittohashar är identiska; samma transfer återanvänds utan ny händelse. |
| A-REORG | `ForkAndReorgTests.AReorgRealScooterCoinServiceDeniesNewExportAndKeepsOldProofHistorical` | En konkurrerande simulerad gren gör det gamla transferkvittot `reorged`; tjänstens nya export ger 409 `not_final`; gamla beviset är endast `VALID_AS_EXPORTED`. |
| A-FABRIC-FORK | `FabricAcceptanceTests.AFabricForkWrongChannelOrUnvalidatedTransactionIsRejectedAndReplayConverges` | P08:s `FabricRegister` och in-process-simulator körs. Omhashade och omsignerade kvitton med fel `channel_id` eller `genesis_hash` avvisas; en invaliderad MVCC-transaktion ger `conflicting_transfer` och `not_found`; en återspelad peer har samma huvud och händelsebytes och tidigare utfärdade kvitton verifierar fortfarande. |
| P11-RESTORE | `ReplayAndRestoreTests.P11RestoreTwoEmptyInstancesPreserveObjectEventHeadAndReceiptHashes` | Samma backup återställs oberoende två gånger med identiska hashar och idempotenta återförsök. |
| P11-REPLAY | `ReplayTests.P11ReplayTwoEmptyEnvironmentsHashIdenticalResultsAndInvalidBranchErrors` | Två miljöer ger samma digest, huvud, replay och `conflicting_transfer` för samma ogiltiga gren. |
| P11-INTERRUPT | `InterruptionTests.P11InterruptTransferBeforeAndAfterCommitHasAtMostOneFinalEvent` | PostgreSQL-adapterns verkliga `BeforeCommitAsync`/`AfterCommitAsync`-hook avbryter transfer vid båda transaktionsgränserna. Samma idempotensnyckel ger högst en slutlig händelse och entydigt resultat. |
| P11-FORK / minne | `ForkAndReorgTests.P11ForkMemoryExternalPrefixRestoreNeverReusesOldReceipt` | Extern prefixåterställning till gammalt huvud följt av konkurrerande transfer återanvänder inte gammalt kvitto och exporterar inte blandade grenar. |
| P11-FORK / PostgreSQL | `ForkAndReorgTests.P11ForkPostgreSqlBackupRollbackAndCompetingHistoryDoNotMixBranches` | Backup vid gammalt huvud återställs, konkurrerande historik läggs till och vinnarkvittot från den gamla grenen är `not_found` i den nya. |
| P11-FORK / simulator | `ForkAndReorgTests.P11ForkScooterCoinCompetingReorgIsNotExportedOrReplayedAsCurrent` | `ProduceBlockOn` skapar konkurrerande historik; gamla kvittot blir `reorged`, huvudet är `not_final` och replay innehåller inte den bortkopplade grenen. |
| P11-FORK / Fabric | `FabricAcceptanceTests.P11ForkFabricCompetingHistoryIsDetectedWithoutLoserReceipt` | Två konkurrerande transfers från samma huvud ger exakt en vinnare och ett MVCC-konfliktblock. Historik, replay och återspelad peer innehåller endast vinnaren; förloraren får inget kvitto. |
| P11-VERSION | `VersionAndAuditTests.P11VersionNextFormatHasNoPartialAcceptance` | Oberoende P11-körning av nästa formatversion visar att endast `unsupported_version` returneras. |
| P11-AUDIT | `VersionAndAuditTests.P11AuditRealOperationsLogsAndEffectiveConfigurationAreLoopbackAndSynthetic` | Verkliga operationsloggar, TRX-loggar som finns och effektiv konfiguration skannas efter icke-loopbackendpoints, förbjudna standardportar och otillåtna resursord. |
| P11-FORK-MEMORY-HOOK | `ForkAndReorgTests.P11ForkMemoryInPlaceHookRestoresHeadAndDetectsCompetingBranch` | In-place-hooken återställer valt huvud, markerar gamla kvitton `reorged` och lägger till en konkurrerande signerad gren utan att blanda historik eller replay. |
| LIVE-SCOOTERCOIN-NODE | `SkippedRows.LiveScooterCoinNodeIsOutsideTheSyntheticAcceptanceGate` | Avsiktligt överhoppad. P11 använder aldrig en riktig nod eller ett externt nät. |

### Allow-lista för skips

Endast följande poster tillåts vara överhoppade med slutkod 0:

1. `LIVE-SCOOTERCOIN-NODE`, eftersom extern nod ligger utanför den syntetiska grinden.

`A-FABRIC-FORK`, `P11-FORK-FABRIC` och `P11-FORK-MEMORY-HOOK` har `allow_skip: false` och måste köras och passera. P11 har inga kvarvarande Fabric-skips eller minneshookskip.

Alla andra skips, inklusive saknade PostgreSQL-binärer, gör att `test-local.ps1` avslutas icke-noll.

## Operatörsprocedure för återställningsövning

Den automatiska, normativa övningen är `scripts/test-local.ps1`. Följande manuella procedur visar exakt vilka PostgreSQL-steg testet utför. Exempelvärdena är syntetiska och portarna ska ersättas med de faktiskt tilldelade lediga loopbackportarna. Använd aldrig en befintlig driftinstans.

1. Sätt verktygs- och källuppgifter och skapa en konsekvent custom-dump efter issue + transfer:

   ```powershell
   $PgBin = 'C:\Program Files\PostgreSQL\18\bin'
   $SourceData = 'D:\vdo-scratch\vdo-restore-source\data'
   $TargetData = 'D:\vdo-scratch\vdo-restore-target\data'
   $SourcePort = 55431
   $TargetPort = 55432
   $Backup = 'D:\vdo-scratch\vdo-restore-source\vdo.backup'
   & "$PgBin\pg_dump.exe" --host 127.0.0.1 --port $SourcePort --username vdo_adapter_test_superuser --dbname vdo_source --format=custom --file $Backup
   ```

2. Stoppa källtjänsten och ta källklustret ur drift innan restore:

   ```powershell
   & "$PgBin\pg_ctl.exe" -D $SourceData -m fast -w stop
   ```

3. Initiera en separat tom målinstans som bara lyssnar på loopback. Rollerna är klusterglobala och ingår inte i `pg_dump`; skapa därför `vdo_owner` och `vdo_app` före restore:

   ```powershell
   & "$PgBin\initdb.exe" -D $TargetData --username vdo_adapter_test_superuser --auth-local=trust --auth-host=trust --no-locale --encoding=UTF8
   Add-Content -LiteralPath "$TargetData\postgresql.conf" -Value "listen_addresses = '127.0.0.1'`nport = $TargetPort"
   & "$PgBin\pg_ctl.exe" -D $TargetData -l 'D:\vdo-scratch\vdo-restore-target\postgres.log' -w -o "-F -p $TargetPort" start
   & "$PgBin\createdb.exe" --host 127.0.0.1 --port $TargetPort --username vdo_adapter_test_superuser vdo_restored
   & "$PgBin\psql.exe" --host 127.0.0.1 --port $TargetPort --username vdo_adapter_test_superuser --dbname postgres --command 'CREATE ROLE vdo_owner NOLOGIN; CREATE ROLE vdo_app NOLOGIN;'
   & "$PgBin\pg_restore.exe" --host 127.0.0.1 --port $TargetPort --username vdo_adapter_test_superuser --dbname vdo_restored --exit-on-error $Backup
   ```

   Om restore görs en andra gång i samma kluster ska rollerna inte skapas igen. Kontrollera `pg_roles` först. Applikationsinloggning och medlemskap i `vdo_app` provisioneras separat enligt `postgresql.md`; inga lösenord ska skrivas i repot.

4. Kontrollera att objekt, händelser och huvud har samma hashar som den avlästa källans motsvarande resultat:

   ```powershell
   & "$PgBin\psql.exe" --host 127.0.0.1 --port $TargetPort --username vdo_adapter_test_superuser --dbname vdo_restored --command 'SELECT object_id, encode(object_hash, ''hex'') AS object_hash, head_sequence, encode(head_event_hash, ''hex'') AS head_hash, owner_key_id, state FROM vdo.vdo_objects ORDER BY object_id;'
   & "$PgBin\psql.exe" --host 127.0.0.1 --port $TargetPort --username vdo_adapter_test_superuser --dbname vdo_restored --command 'SELECT object_id, sequence, operation, encode(event_hash, ''hex'') AS event_hash FROM vdo.vdo_events ORDER BY register_sequence;'
   ```

5. Skicka exakt samma redan committade transfer med samma JSON-body och samma `Idempotency-Key` som före backup. Förväntat resultat är ursprungliga `event_hash`, `sequence`, `receipt_hash` och status `final`, inte en ny händelse. Kontrollera att antalet förblir två:

   ```powershell
   & "$PgBin\psql.exe" --host 127.0.0.1 --port $TargetPort --username vdo_adapter_test_superuser --dbname vdo_restored --command 'SELECT count(*) AS event_count FROM vdo.vdo_events;'
   ```

   Det fulla signerade återförsöket och jämförelsen av objekt-, händelse-, huvud-, replay- och kvittohashar körs av A-RESTORE och P11-RESTORE. En manuell SQL-läsning ersätter inte det kryptografiska provet.

6. Stoppa målkatalogen efter övningen och ta bort endast de uttryckligen skapade testkatalogerna:

   ```powershell
   & "$PgBin\pg_ctl.exe" -D $TargetData -m fast -w stop
   ```

## Vad grinden inte bevisar

- **Inget verkligt Fabric-nätverk.** Båda Fabric-raderna i P11 kör nu P08:s `FabricRegister`, `FabricReceiptVerifier`, `FabricLedgerSimulator` och `SimulatedFabricGateway` helt in-process. De bevisar kanal-/genesisbindning, hantering av ej validerade och konkurrerande transaktioner samt deterministisk peer-replay i simulatorn. Ett live Fabric-nät med verkliga peers, orderers, chaincode-livscykel och Fabric:s faktiska MVCC-motor är fortfarande inte bevisat. P11 använder varken Docker eller externa endpoints, och P08:s separata live-tester ingår inte i P11.
- **Ingen verklig ScooterCoin-nod.** Reorg och UTXO-länkar bevisas endast i den deterministiska `scootercoin-simnet`-simulatorn. Ingen extern nod, huvudnätsport eller publik testkedja används.
- **Ingen produktionsnyckelhantering.** Genererade utvecklar- och testnycklar bevisar inte HSM, krypterat nyckelarkiv, rotation, återkallande av nyckel eller säker produktionsprovisionering.
- **Ingen produktionsautentisering eller tenantmodell.** Utvecklarheadern är endast lokal testautentisering.
- **Ingen oberoende SQL-operatörsgaranti.** SQL-kvittot är en operatörsattestation. Grinden bevisar restore- och hashintegritet, inte skydd mot en administratör som ersätter både databas och signeringsnyckel.
- **Ingen evig offlinefinalitet.** `VALID_AS_EXPORTED` är historiskt och anger aldrig aktuellt registertillstånd eller aktuell bästa kedja.
- **Ingen bevisad claims- eller originalsanning.** Endast format, hashar, signaturer och registerprofiler kontrolleras.

Den befintliga CI-grindens NuGet-restore och sårbarhetsmetadata är separata från P11:s nätverksaudit. P11-auditen avser testernas tjänste-, register- och CLI-resurser.

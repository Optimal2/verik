---
title: "PostgreSQL-register: last, konkurrens och återställning"
date: 2026-12-08
status: "Mätt lokalt med syntetiska data"
---

# PostgreSQL-register: last, konkurrens och återställning

## Syfte och avgränsning

Testerna i `tests/Vdo.Register.PostgreSql.Tests` mäter den verkliga C#-adaptern mot ett tillfälligt lokalt PostgreSQL-kluster på `127.0.0.1`. Alla objekt, identiteter, nycklar och händelser är syntetiska. Testnycklar skapas vid körningen eller härleds deterministiskt av testramverket; inga driftnycklar eller kunddata används.

Den snabba grinden innehåller reducerade varianter av last- och planproven. Den fulla lastkörningen aktiveras uttryckligen:

```powershell
pwsh -NoProfile -File scripts/local-ci.ps1 -Snabb -MedPostgres -MedPostgresLast
```

`-MedPostgresLast` implicerar `-MedPostgres`. Utan flaggan filtreras testerna med trait `KraverPostgresLast=true` bort. Med flaggan körs de tunga proven i en separat adapterkörning efter att de övriga testmodulerna har avslutats, så att `initdb` och andra klusteroperationer inte konkurrerar med lastprovet. Ett separat mätvärdesflöde kan väljas med miljövariabeln `VDO_POSTGRES_LOAD_RESULTS`; den ska peka till en lokal scratchfil, aldrig till spårade testdata.

## Uppmätt lång körning

Referensmätningen gjordes 2026-12-08 på en lokal Windows 10 Pro-arbetsstation med AMD Ryzen Threadripper 1920X, cirka 64 GiB RAM, PostgreSQL 18.7 och .NET SDK 10.0.404. Klustret lyssnade endast på loopback. Som i adaptertesterna var `fsync=off`, `synchronous_commit=off` och `full_page_writes=off`. Detta är ett testkluster, inte en rekommenderad driftkonfiguration.

| Mätning | Resultat |
|---|---:|
| Objekt | 200 |
| Händelser | 2 000 (en issue och nio transfer per objekt) |
| Samtidiga arbetare | 32 |
| Skrivfasens totala tid | 161,380 s |
| Genomströmning i skrivfasen | 12,39 händelser/s |
| Latens p50 | 2 428,295 ms |
| Latens p95 | 3 788,186 ms |
| Latens p99 | 4 173,455 ms |
| Nya PostgreSQL-deadlocks | 0 |
| Seed av plan-testdata | 200 000 händelser på 30,647 s |

Latens mäts per adapteranrop från anrop till svar och inkluderar validering, läsning, låsväntan och commit. Genomströmningen omfattar endast skrivfasen; den efterföljande kontrollen av historik och samtliga kvittossignaturer mäts inte. Percentilerna beräknas med närmaste rang. Den globala replay-ordningen serialiserar skrivningar avsiktligt, så latenserna innehåller kötid och ska inte tolkas som enskilda SQL-svarstider.

Maskinvaran är väsentlig: siffrorna är en enskild mätning på en delad arbetsstation, inte en kapacitetsgaranti eller ett produktionsriktvärde. Annan lagring, processor, PostgreSQL-konfiguration eller samtidig belastning ger andra resultat. Testets deterministiska acceptansvillkor är antal, hashar, historik, felkoder och frågeplaner — inte en viss genomströmning.

## Garantier som testerna bevisar

| Område | Test och observerbart bevis |
|---|---|
| Samma huvud | 32 klienter släpps samtidigt mot samma huvud. Exakt en transfer blir `final`; övriga 31 ger `conflicting_transfer` med vinnarens aktuella huvud. Objektsekvenserna är exakt 0 och 1 och globala replay-positionerna 1 och 2, utan lucka eller dubblett. |
| Konkurrent append | Den långa varianten skriver 2 000 händelser över 200 objekt med 32 arbetare. Varje historik replayar till sitt slutliga huvud, varje lagrat kvitto har kanoniska bytes, giltig hash och giltig syntetisk testsignatur. `pg_stat_database.deadlocks` ökar inte. Den snabba varianten gör samma kontroller med 200 händelser över 20 objekt. |
| Isolering och lås | En hook observerar `transaction_isolation = serializable` och exklusivt advisory-lås före commit. Samma funktion anropad i en `READ COMMITTED`-transaktion avvisas med `VDO01`; testet misslyckas därför om skrivkravet sänks. Databasfunktionen läser huvudet med `SELECT ... FOR UPDATE` och gör en villkorad huvuduppdatering. Adaptern håller dessutom advisory-låset på sessionsnivå från före `BEGIN` till efter transaktionens slut. |
| Omkörning | Injicerade `40001` och `40P01` körs om i en ny SERIALIZABLE-transaktion med samma idempotensnyckel, request-hash och redan signerade kvitto. Exakt en händelse finns efteråt. Utmattade försök ger `register_unavailable` och lämnar inga delvisa rader. |
| Dödad anslutning | `pg_terminate_backend` används efter funktionsskrivning men före commit. Anropet ger `register_unavailable`, ingen delvis händelse/idempotenspost/kvitto finns, och exakt samma begäran committar därefter en gång. Ett osäkert utfall läses först upp via idempotensnyckeln. |
| Statement timeout | En verklig `statement_timeout` ger `57014`, mappas till `register_unavailable` och lämnar ingen delvis skrivning. Samma begäran lyckas vid försök efter felet och ett ytterligare försök returnerar samma resultat utan dubblett. |
| Efter commit | En syntetisk klienttimeout efter commit löses genom `vdo_get_idempotent_result`. Klienten får det redan committade slutresultatet; inget kvitto eller erkännande försvinner och ingen omkörning skapar en ny händelse. |
| Omstart | Issue och transfer som är committade och erkända finns kvar efter `pg_ctl`-omstart. En transfer som dödats före commit är helt frånvarande efter omstart. Dess exakta idempotenta återförsök lägger till exakt en komplett händelse. |
| Migration | En databas med endast `001_schema.sql` får ett giltigt syntetiskt objekt, en issue, idempotenspost och kvitto. Uppgradering med `002_functions.sql` lämnar alla data oförändrade och adaptern kan läsa och idempotent återanvända issuen. Att tillämpa aktuella migrationer igen ändrar varken huvudbokens tider eller data. Schema-dumparna är identiska efter normalisering av PostgreSQL 18:s avsiktligt slumpmässiga `\restrict`- och `\unrestrict`-token. |
| Logisk backup/restore | `pg_dump` återställs med `pg_restore` i en ny tom databas. Samma deterministiska `vdo-proof-v1`-export före och efter restore är byteidentisk. Ett exakt transferåterförsök returnerar ursprungsresultatet utan ny händelse. |
| Het frågeväg | Vid 200 000 händelser använder head-uppslaget `(object_id, register_network)` och history-läsningen `(object_id) ORDER BY sequence` `Index Scan`. Ingen `Seq Scan` förekommer i någon av de analyserade planerna. Den snabba varianten kontrollerar samma frågor vid 2 000 händelser. Befintliga primär-/unikindex räcker; ingen migration eller nytt index tillades. |

## Defekter som mätningen hittade och rättade

1. **Fel mappning av avbruten backend och statement timeout.** PostgreSQL `57P01` och `57014` blev tidigare `internal`. Det gav en missvisande permanent felklass och för `57P01` gjordes ingen idempotent uppläsning av ett eventuellt committat resultat. Båda mappas nu till `register_unavailable`; skrivvägen försöker först läsa ursprungsresultatet. Regressionstesterna ovan bevisar rollback, uppläsning och dubblettskydd.
2. **Retry-utmattning vid oberoende samtidiga skrivningar.** Det transaktionella advisory-låset kunde tas efter att den serialiserbara snapshoten etablerats. Väntande skrivare kunde få upprepade `40001` och även oberoende issues kunde misslyckas efter standardfyra försök. Adaptern tar nu samma advisory-lås på sessionsnivå före `BEGIN`, så att snapshoten skapas efter väntan. Funktionens transaktionslås och SERIALIZABLE-krav är oförändrade. Testet med 32 mot samma huvud och lasttestet med oberoende objekt är regressionsskydd.

Ingen serialiserad formatversion, databastabell eller migrationsfil ändrades.

## Vad som inte är bevisat

- **Inte multi-node PostgreSQL.** Testerna använder en enda lokal instans och bevisar inte klusterkoordinering mellan flera PostgreSQL-noder.
- **Inte replikeringsfailover.** Synkron/asynkron replikering, val av ny primär, replikationsluckor och split brain ingår inte.
- **Inte fysisk kraschdurabilitet.** Omstarten är en kontrollerad processomstart. Med de avstängda durability-inställningarna bevisar testet inte överlevnad vid strömavbrott, OS-krasch eller förlorad lagring.
- **Inte en illvillig DBA.** En superuser eller kontrollant av `vdo_owner` kan ersätta data, funktioner och signeringsnyckel. Hashar och kvitton kan stödja upptäckt men skyddar inte mot en sådan aktör.
- **Inte produktionskryptografi eller produktionskapacitet.** Testsvitens syntetiska signaturprovider bevisar adapterbindningar i testprofilen, inte HSM, nyckellagring eller kryptografisk produktionsprestanda.
- **Inte godtycklig driftbackup.** Den logiska dumpen bevisar det testade schemat och dess data i ett nytt tomt testkluster. Rollprovisionering, kryptering, off-site-lagring, retention och återställningstid måste hanteras separat av driften.

---
title: "PostgreSQL-register för verifierbara digitala objekt"
date: 2026-12-08
status: "Lokalt schema och integrationstester"
---

# PostgreSQL-register

Detta paket innehåller databasschemat, migrationerna, append-only-skyddet och de lagrade funktioner som P05:s C#-adapter ska använda. Det innehåller ännu ingen C#-adapter. Alla testdata är syntetiska och testerna ansluter endast till en tillfällig lokal PostgreSQL-instans på `127.0.0.1`.

## Schema och migrationer

Migrationerna ligger i `deploy/local/postgresql/migrations/` och tillämpas i filnamnsordning. `PostgresMigrationRunner.ApplyAsync` beräknar SHA-256 över varje fil och sparar filnamn, checksumma och tidpunkt i `public.schema_migrations`. Varje körning och dess huvudbokspost ligger i samma transaktion.

- En redan registrerad fil med samma checksumma hoppas över.
- En redan registrerad fil med ändrad checksumma avvisas innan någon ny migration körs.
- En rådgivande transaktionslåsning förhindrar att två migrationskörningar gör huvudboksbedömningen samtidigt.
- Ändra aldrig en publicerad migration. Lägg i stället till ett nytt numrerat filnamn.

Första körningen måste göras av en databasadministratör eftersom den skapar de två inloggningslösa rollerna. Därefter kan ett migrationskonto som är medlem i `vdo_owner` användas. Registret använder schemat `vdo`.

| Tabell | Syfte och viktigaste regler |
|---|---|
| `vdo.vdo_objects` | Kanoniska objektbytes, objekt-hash, registernät samt det muterbara huvudet, ägare och status. `object_id` är primärnyckel och `object_hash` är unik. |
| `vdo.vdo_events` | Append-only-historik med global `register_sequence`, objektsekvens, händelsehash, föregångarhash, operation och kanoniska bytes. |
| `vdo.vdo_idempotency` | Binder idempotensnyckel till `request_hash`, operation, objekt och ursprungligt resultat. |
| `vdo.vdo_receipts` | Ett kvitto per `(object_id, event_hash)` med status, kanoniska bytes och observationstid. |
| `vdo.vdo_replay_state` | Intern räknare för nästa globala replay-position. Endast ägarfunktionerna skriver till den. |

Unika regler, främmande nycklar och index finns för objektidentitet/hash, `(object_id, sequence)`, `event_hash`, `register_sequence` och idempotensnyckel. Den främmande nyckeln för `(object_id, previous_hash)` är uppskjuten till commit. Råa claims indexeras inte.

## Roller och minsta rättigheter

- **`vdo_owner`** äger schema, tabeller, triggers och funktioner. Rollen används för migration och är `NOLOGIN`.
- **`vdo_app`** är applikationsrollen och är `NOLOGIN`. Ett syntetiskt eller driftmässigt inloggningskonto kan ärva rollen.

Applikationsrollen har `USAGE` på schemat, `SELECT` på de fyra registerkontrakts­tabellerna samt `EXECUTE` på de fyra publika funktionerna nedan. Den har inga direkta skrivrättigheter till tabellerna. Skrivningar går genom `SECURITY DEFINER`-funktioner med fast `search_path`; funktionerna innehåller ingen dynamisk SQL.

Applikationsrollen kan därför varken ändra tabelldefinitioner, inaktivera triggers eller uppdatera, radera och trunkera historik. Samma skydd gäller direkta skrivningar som kringgår den avsedda funktionen.

## Append-only och integritet

`vdo_events`, `vdo_idempotency` och `vdo_receipts` har statement-triggers som avvisar `UPDATE`, `DELETE` och `TRUNCATE`. Objekt kan inte raderas eller trunkeras. Vid objektuppdatering får endast huvud, ägare och status ändras; objektbytes, objekt-hash, registernät och skapelsetid är oföränderliga.

En händelse måste uppfylla alla dessa villkor i samma transaktion:

1. `issue` har sekvens 0 och `previous_hash = NULL`. Övriga operationer har sekvens större än 0 och en föregångare.
2. Sekvensen är exakt föregående huvudsekvens + 1.
3. `previous_hash` är exakt den lagrade föregående händelsens `event_hash`.
4. Objekthuvudet flyttas exakt ett steg till den nya händelsen och dess föregångare är det gamla huvudet.
5. En uppskjuten constraint-trigger kontrollerar vid commit att varje infogad händelse verkligen blev objektets huvud. En huvuduppdatering med villkor som träffar noll rader kan därför inte lämna kvar en ensam händelse.
6. `revoke` ger status `revoked`; därefter accepteras inga fler händelser.

### Skyddet har en uttrycklig gräns

Skyddet stoppar applikationsrollen och även oavsiktliga direkta ändringar från ägarrollen. Det skyddar **inte** mot en illvillig superuser eller någon som kontrollerar `vdo_owner`. En sådan aktör kan inaktivera triggers, ändra funktioner, ersätta hela databasen eller återställa en gammal backup. Signerade historikbytes och externa hashar kan göra sådana ändringar upptäckbara men hindrar dem inte. Replikering, backupåterställning och extern förankring är separata driftgarantier.

PostgreSQL-funktionerna tolkar inte JSON och verifierar inte signaturer, ägarkedja, kanonisering eller kvittohash. Dessa kontroller är obligatoriska i P05 innan en funktion anropas. Databasen skyddar kedjans strukturella integritet och atomiska skrivningar, inte hela den kryptografiska registerpolicyn.

## Transaktioner, konkurrens och stabil replay

Alla skrivningar kräver **`SERIALIZABLE`**. Valet följer arkitekturen och ger en gemensam skyddsnivå även när fler databasregler tillkommer. `vdo_append_event` läser objektraden med `SELECT ... FOR UPDATE`, kontrollerar förväntat huvud inne i låset och uppdaterar huvudet med gamla huvudvärden som villkor.

Dessutom håller varje skrivfunktion ett globalt rådgivande transaktionslås fram till commit. C#-adaptern tar samma rådgivande lås på sessionsnivå före `BEGIN` och släpper det först efter commit eller rollback. Därmed får en väntande skrivare sin serialiserbara snapshot efter låsväntan i stället för före den. Låset och räknaren i `vdo_replay_state` ger två egenskaper:

- replay-positionen tilldelas monotoniskt,
- ingen senare position kan committas före en tidigare position.

En vanlig PostgreSQL-sekvens räcker inte för den andra egenskapen, eftersom en transaktion kan få ett sekvensvärde och committa efter en annan transaktion. Den enkla globala serialiseringen är ett medvetet genomströmningsavtag för den stabila `Replay`-markören. Den kan optimeras först genom ett nytt, bevisat ordningsbeslut.

PostgreSQL kan returnera `40001` vid serialiseringskonflikt och `40P01` vid deadlock. P05 ska göra ett begränsat antal omkörningar i en **ny** serialiserbar transaktion med samma idempotensnyckel och samma `request_hash`. Efter omkörning kan en förlorande transfer korrekt ge `conflicting_transfer`. Ett idempotensåterförsök returnerar alltid det redan committade ursprungsresultatet utan ny händelse.

`vdo_replay(after_cursor, limit)` returnerar rader i stigande `register_sequence`. Startmarkören är 0 och den första positionen är 1. Gränsen är 1–1000. Nästa anrop använder sista returnerade positionen som `after_cursor`.

## Funktioner som P05 ska anropa

Samtliga skrivresultat har kolumnerna:

```text
(register_sequence bigint, sequence bigint, event_hash bytea,
 status text, canonical_receipt bytea, replayed boolean)
```

### Utfärda

```text
vdo.vdo_issue(
  p_idempotency_key text,
  p_request_hash bytea,
  p_object_id uuid,
  p_object_hash bytea,
  p_canonical_object bytea,
  p_register_network uuid,
  p_owner_key_id text,
  p_created_at timestamptz,
  p_event_hash bytea,
  p_canonical_event bytea,
  p_canonical_receipt bytea,
  p_observed_at timestamptz
)
```

### Transfer eller revoke med förväntat huvud

```text
vdo.vdo_append_event(
  p_idempotency_key text,
  p_request_hash bytea,
  p_operation text,
  p_object_id uuid,
  p_sequence bigint,
  p_event_hash bytea,
  p_previous_hash bytea,
  p_expected_previous_hash bytea,
  p_canonical_event bytea,
  p_owner_key_id text,
  p_canonical_receipt bytea,
  p_observed_at timestamptz
)
```

`p_operation` är `transfer` eller `revoke`. För `issue` används alltid `vdo_issue`.

### Läsa ursprungligt idempotensresultat

```text
vdo.vdo_get_idempotent_result(
  p_idempotency_key text,
  p_request_hash bytea
)
```

Funktionen kan användas efter en osäker klienttimeout. Samma nyckel och annan request-hash avvisas.

### Global replay

```text
vdo.vdo_replay(
  p_after_cursor bigint,
  p_limit integer
)
```

Resultatet är `(register_sequence, object_id, sequence, event_hash, previous_hash, operation, canonical_event, recorded_at)`.

P05 ska dessutom återanvända `PostgresMigrationRunner.ApplyAsync` för migrationer. För varje `Issue`, `Transfer` och `Revoke` ska adaptern validera kommandot, beräkna `request_hash` över hela den kanoniska begäran, starta serialiserbar transaktion, anropa rätt funktion och committa. Först efter commit får svaret betraktas som `final` enligt SQL-spåret.

## Felkodsmappning

Den stabila mappningen använder både SQLSTATE och prefix i meddelandet. P05 ska exponera arkitekturens felkod och säkra fältdetaljer, inte rå SQL eller stackspår.

| SQLSTATE | Meddelandeprefix | Arkitekturens kod |
|---|---|---|
| `VDO01` | `invalid_event:` | `invalid_event` |
| `VDO02` | `already_exists:` | `already_exists` |
| `VDO03` | `not_found:` | `not_found` |
| `VDO04` | `revoked:` | `revoked` |
| `VDO05` | `stale_head:` | `stale_head` |
| `VDO06` | `conflicting_transfer:` | `conflicting_transfer` |
| `VDO07` | `idempotency_conflict:` | `idempotency_conflict` |
| `VDO08` | `policy_denied:` | `policy_denied` |
| `23505` | Unik kollision som inte fångats av funktionen | `already_exists`, om inte idempotensnyckeln först visar `idempotency_conflict` |
| `40001`, `40P01` | Serialisering/deadlock | Begränsad omkörning med samma idempotensdata; vid utmattade försök `register_unavailable` |
| `42501` | Nekad databasrättighet | `policy_denied` eller `internal` beroende på om felet är ett avsiktligt policybeslut |

En ändrad migrationsfil ger `InvalidDataException` från migrationsköraren och är ett drift-/installationsfel, inte ett registerkommando med egen arkitekturkod.

## Köra testerna

Installera PostgreSQL-binärer och ange katalogen vid behov:

```text
VDO_PG_BIN=C:\Program Files\PostgreSQL\18\bin
dotnet test deploy/local/postgresql/tests/PostgresSchema.Tests/PostgresSchema.Tests.csproj --configuration Release
```

På Windows är standardvägen `C:\Program Files\PostgreSQL\18\bin`; på andra system söks `PATH`. Om `initdb` och `pg_ctl` inte hittas misslyckas testerna med en tydlig instruktion. De hoppas aldrig över PostgreSQL-kraven.

Fixture:n skapar ett nytt datakatalogträd under `VERIK_TEST_SCRATCH` när variabeln finns, annars under systemets tillfälliga katalog. Den väljer en ledig loopbackport, lyssnar bara på `127.0.0.1` och använder aldrig port 5432 eller en befintlig instans. Endast den syntetiska testsuperanvändaren har `trust`; applikationsinloggningen använder SCRAM. Klustret stoppas och katalogen tas bort även vid testfel.

## Tolkningar där arkitekturen lämnar valet öppet

- Schema heter `vdo`; arkitekturens tabell- och kolumnnamn är oförändrade.
- Rollerna heter `vdo_owner` och `vdo_app` och skapas som `NOLOGIN`. Verkliga inloggningskonton provisioneras separat.
- Applikationsrollen får ingen direkt `INSERT`, eftersom de lagrade funktionerna är den enda avsedda skrivvägen. Detta är snävare än arkitekturens minimikrav.
- `vdo_replay_state` är en intern tilläggstabell för stabil global ordning. Första replay-position är 1 och startmarkör 0.
- Det globala rådgivande låsets nyckel är `514550482539857920`; migrationsköraren använder `514550482539857921`.
- Egna SQLSTATE-värden `VDO01`–`VDO08` mappas enligt tabellen ovan.
- `owner_key_id` lagras som text och härleds av P05 från den redan verifierade historiken. Databasen kan inte härleda den ur opaka kanoniska bytes.
- `created_at`, `observed_at` och `recorded_at` använder `timestamptz`. Händelsens deklarerade `occurred_at` finns i `canonical_event`, inte som en extra kolumn.
- Skrivfunktionerna skapar endast `final` SQL-kvitton eftersom SQL-finalitet inträffar vid commit. Tabellen tillåter även kontraktets statusar `pending` och `reorged` för kompletta lagrade representationer.
- Replay-gränsen är högst 1000 rader per anrop.

## C#-adapter (P05b)

Avsnitten ovan beskriver P05a:s schema och databastester. `Vdo.Register.PostgreSql` är den efterföljande C#-adaptern. Den använder oförändrade migrationer och lagrade funktioner; ingen ny migration har lagts till. Adapterns enda nya externa beroende är **Npgsql 10.0.0**, pinnat i rotkatalogens `Directory.Packages.props`, med licens **MIT**.

### Konfiguration och P07-uppstart

P07 skapar adaptern med en anslutningssträng som tjänstens konfiguration redan har läst, installationens nät-UUID samt implementationer av `ISignatureVerifier` och `IReceiptSigner`:

```csharp
var register = new PostgreSqlRegister(
    connectionString,
    installationNetwork.ToString("D"),
    signatureVerifier,
    receiptSigner,
    new PostgreSqlRegisterOptions
    {
        MaxWriteAttempts = 4,
        RetryBaseDelay = TimeSpan.FromMilliseconds(25),
        CommandTimeoutSeconds = 30,
    });
```

Resultatet registreras som den enda `IRegister` för installationen. Biblioteket läser inte konfigurationsfiler, miljövariabler eller anslutningssträngar från disk och loggar aldrig anslutningssträngen. Anslutningen vid normal drift ska använda ett inloggningskonto som ärver `vdo_app`, inte `vdo_owner` eller en superuser.

Migration är en separat administrativ åtgärd. P07 eller installationsprogrammet kan återanvända `PostgresMigrationRunner.ApplyAsync` från adapterassemblyn med en öppen administratörsanslutning och en uttryckligen angiven migrationskatalog. Migrationskontot behöver rättigheterna som beskrivs i P05a:s avsnitt. Anslutningen för migrationskontot återanvänds inte som applikationsanslutning.

`PostgreSqlRegisterOptions` har följande standardvärden och gränser:

| Inställning | Standard | Tillåtet intervall |
|---|---:|---:|
| `MaxWriteAttempts` | 4 totalt, inklusive första försöket | 1–8 |
| `RetryBaseDelay` | 25 ms | 0 ms–10 s |
| `CommandTimeoutSeconds` | 30 s per databaskommando | 1–300 s |

### Verifiering, skrivning och finalitet

Före varje ny `Issue`, `Transfer` eller `Revoke` validerar adaptern modell, kanoniska bytes, hashbindningar och signaturer. Objektets utfärdarsignatur och händelsens aktörssignatur verifieras kryptografiskt. Transfer och revoke kontrolleras dessutom mot den fulla lagrade historiken med `VdoHistory.Replay`; aktör, ägare, sekvens, föregångare, registerbindning och terminal revoke kontrolleras innan den lagrade funktionen anropas.

Request-hashen beräknas med `RegisterRequestHash` över hela den kanoniska begäran. Varje skrivförsök använder en ny anslutning och en ny **SERIALIZABLE**-transaktion. Objekt, händelse, idempotenspost och kanoniskt kvitto skrivs atomiskt av `vdo_issue` eller `vdo_append_event`. Svaret returneras som `final` först efter lyckad commit.

SQL-kvittot har `track = "postgresql"`, `protocol_version = "vdo-sql-register-v1"`, `role = "authoritative"` och detaljen `{"isolation":"serializable"}`. Kvittot signeras innan funktionen anropas och lagras som opaka kanoniska bytes. Den globala replay-positionen läses via replay och dupliceras inte i det signerade kvittot.

Läsningsvägarna deserialiserar strikt, kontrollerar hashar, signaturer och att återserialisering ger exakt samma kanoniska bytes. `GetHead` härleder ägare och status ur hela historiken i stället för att lita på en fristående ägartext. `GetReceipt` kontrollerar att kvittot hör till efterfrågat objekt och exakt händelsehash.

### Omkörning, timeout och cancellation

Endast PostgreSQL `40001` och `40P01` omkörs automatiskt. Standardpolicyn gör högst fyra försök med 25, 50 och 100 ms fördröjning mellan försöken. Fördröjningen fördubblas per försök och begränsas till åtta gånger grundvärdet. Varje omkörning sker i en ny SERIALIZABLE-transaktion med **samma idempotensnyckel, request-hash och redan signerade kvitto**. En förlorande transfer kan därför efter omkörning ge `conflicting_transfer`. Utmattade försök ger `register_unavailable`.

En timeout eller annan osäker klient-/anslutningsfel orsakar inte en blind ny skrivning. Det gäller även PostgreSQL `57P01` (dödad backend) och `57014` (statement timeout), som mappas till `register_unavailable` efter uppläsningsförsöket. Adaptern läser `vdo_get_idempotent_result` med samma nyckel och request-hash. Om skrivningen hann committas returneras det ursprungliga resultatet. Om inget committat resultat kan läsas ges `register_unavailable`; anroparen kan sedan göra exakt samma idempotenta begäran igen. En annan request-hash med samma nyckel ger alltid `idempotency_conflict`.

Anroparens `CancellationToken` skickas till öppning, kommandon, commit och väntetider. Begärd cancellation avbryter utan att översättas till en annan registerkod. En kommando-timeout som inte kommer från anroparens token hanteras som osäkert registerutfall enligt ovan.

### Felkodsmappning i adaptern

Endast `RegisterException` med arkitekturens stabila kod och godkända fältdetaljer exponeras. Rå SQL, PostgreSQL-meddelanden, stackspår och anslutningsuppgifter ingår inte. För `stale_head` och `conflicting_transfer` försöker adaptern läsa aktuellt huvud och bifoga `actual_head_event_hash`, `actual_head_sequence` och `expected_previous_hash`.

| SQLSTATE eller förhållande | Publik kod eller åtgärd |
|---|---|
| `VDO01` | `invalid_event` |
| `VDO02` | `already_exists` |
| `VDO03` | `not_found`; vid första idempotensuppslag betyder det att ny skrivning kan fortsätta |
| `VDO04` | `revoked` |
| `VDO05` | `stale_head`, med säkra huvuddetaljer när de kan läsas |
| `VDO06` | `conflicting_transfer`, med säkra huvuddetaljer när de kan läsas |
| `VDO07` | `idempotency_conflict` |
| `VDO08` | `policy_denied` |
| `23505` | `already_exists` |
| `23502`, `23503`, `23514`, `23P01` | `invalid_event` |
| `42501` | `policy_denied` |
| `40001`, `40P01` | Begränsad omkörning; därefter `register_unavailable` |
| `57P01`, `57014` | Idempotent uppläsning av osäkert skrivutfall; därefter `register_unavailable` om inget committat resultat finns |
| Annan `PostgresException` | `internal` |
| Annan `NpgsqlException`, timeout utan committat idempotensresultat | `register_unavailable` |
| Ogiltig kanonisk modell från `Vdo.Core` | Dess befintliga stabila `invalid_object`, `invalid_event`, `unsupported_version` eller motsvarande kod |

### Replay och sidgränser

PostgreSQL-markören är `p:N`, där `N` är den sista returnerade globala `register_sequence`. Första anropet använder `null`; detta motsvarar databasens startmarkör 0. Gränsen är 1–1000. Adaptern anropar `vdo_replay`, läser motsvarande objektbytes och returnerar rader i stigande global ordning. `NextCursor` sätts endast när ytterligare en rad finns. Samma avslutade intervall ger samma objekt- och händelsebytes även efter omstart av det isolerade testklustret.

### Lokala adaptertester

```text
dotnet test tests/Vdo.Register.PostgreSql.Tests/Vdo.Register.PostgreSql.Tests.csproj --configuration Release
```

Testerna skapar ett eget kluster med `initdb`, en ledig loopbackport och en egen datakatalog. De använder aldrig en befintlig tjänst eller databas. Klustret kan startas om inom ett test och stoppas och tas bort efter sviten. Katalogen ligger under `VERIK_TEST_SCRATCH` när variabeln finns, annars under systemets tillfälliga katalog.

Om `initdb` och `pg_ctl` saknas rapporterar det adapterspecifika xUnit-ramverket samtliga tester som **skippade** med en orsak som anger `VDO_PG_BIN`. De rapporteras inte som godkända. När binärer finns körs samtliga konformitetsfall och adapterspecifika acceptansfall utan adapterspecifik skip.

Uppmätta last-, konkurrens-, felinjektions-, migrations-, backup- och frågeplansresultat finns i [PostgreSQL-register: last, konkurrens och återställning](postgresql-last.md). Den engelska sammanfattningen ligger i [docs/en/postgresql.md](../en/postgresql.md).

## Valfri ScooterCoin-batchankring (P16)

Migration `003_scootercoin_anchoring.sql` lägger till ankringens batch-, observations- och kvittostate utan att ändra
registrets append-only-tabeller eller lagrade skrivfunktioner. Den auktoritativa SQL-finaliteten är oförändrad.
Batchning, kraschåterställning, bevisexport och driftgränser beskrivs i
[PostgreSQL-batchankring i ScooterCoin](postgresql-ankring.md).

## Tolkningar

- C#-adaptern använder prefixet `p:` för att skilja PostgreSQL-markörer från minnesadapterns `m:` utan att ändra kontraktets markörtyp.
- SQL-kvittots detaljer innehåller endast isoleringsgarantin. Den globala positionen hämtas ur replay, eftersom den allokeras inom den lagrade funktionen och inte ska gissas före skrivning.
- En osäker timeout löses först genom idempotent läsning. Adaptern startar inte automatiskt en ny skrivtransaktion för timeout, eftersom commitstatus då inte är känd.
- Head-to-head-testet använder en intern testhook för att ge båda adaptrarna exakt samma registerbindning och därmed samma kanoniska objekt- och händelsehashar. Produktionskonstruktorn tillåter inte denna åsidosättning.
- Den blockerande record-jämförelsebuggen för `VdoReceipt.Details` rättades genom kanonisk värdejämförelse i `Vdo.Core`. Varken publik modellsignatur eller serialiserat format ändrades.
- Läsningar använder PostgreSQL:s normala isolering; kravet på SERIALIZABLE gäller alla skrivningar. Append-only, unika regler och signerade kanoniska bytes ger läsintegriteten.

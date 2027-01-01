---
title: "Arkitektur för verifierbara digitala objekt"
date: 2026-12-08
status: "Normerande arkitektur. Skrevs före implementationen och hålls i takt med den."
---

# Arkitektur för verifierbara digitala objekt

## 1. Mål och fasta gränser

Plattformen ska utfärda, överlåta, återkalla, exportera och verifiera digitala certifikat. Ett exporterat bevis ska kunna kontrolleras utan tjänsten, utan utgivarens drift och utan någon kedjeanslutning. Kärnan ska inte kräva coin, kryptovalutaadress eller blockbekräftelse.

Följande är fasta beslut i detta förslag:

- **Ett auktoritativt register per objekt**, valt vid utfärdandet, och en aktiv registeradapter per installation.
- **PostgreSQL först.** MySQL och SQL Server kvalificeras senare genom samma kontrakt.
- **Fabric är ett separat, självhostat flerpartsspår.**
- **ScooterCoin är frivilligt och aldrig ett kärnberoende.** Ett hashkvitto är inte samma sak som en klientvaliderad överlåtelse.
- Objektformatet är **`vdo-object-v1`** och bevisformatet **`vdo-proof-v1`**. `Vdo` är en teknisk arbetsförkortning, inte ett produktnamnsförslag.
- Kärnoperationerna är **`Issue`**, **`Transfer`** och **`Revoke`**; läs- och exportstödet är **`GetObject`**, **`GetHistory`**, **`GetHead`**, **`GetReceipt`** och **`Replay`**.
- Ingen konsensusändring, soft fork, postkvantväg på kedjan, ny valuta, coinswap, brygga, generell kontraktsmotor eller automatiskt verkställande DAO ingår.
- Alla exempel och tester är syntetiska. Huvudnät, publik testkedja, explorer, börs, staking och kundmiljö används inte.

## 2. Begrepp och tillitsmodell

Ett **objekt** är det oföränderliga, signerade certifikatet. Ett objekt kan till exempel innehålla syntetiska claims och en hash av ett externt dokument. Originalfilen och privata nycklar lagras inte på en publik kedja.

En **händelse** är en signerad tillståndsändring i objektets append-only-historik. Historiken börjar med `issue`, fortsätter med noll eller flera `transfer` och kan avslutas med ett `revoke`. Värdena i händelsefältet `operation` är alltså gemena; motsvarande registeroperationer skrivs `Issue`, `Transfer` och `Revoke`.

Ett **bevis** innehåller objektet, hela historiken, huvudet och registerkvitton vid exporttillfället. Det är ett datum- och registerbundet påstående, inte ett löfte om oförändrat tillstånd för all framtid.

En **nyckelreferens** består av `key_id`, `suite` och `public_key`. En inbäddad publik nyckel är inte automatiskt betrodd. Offlineverifieraren har ett separat, lokalt tillitsarkiv med betrodda utfärdare, innehavare, register och exportnycklar. Tillitsarkivet anger även nät, giltighetstid och historisk nyckelanvändning. Format `vdo-trust-archive-v2` kan dessutom ange `compromised_from` för en nyckel utan att objekt- eller bevisformatet ändras.

## 3. Kärnflöden

### 3.1 Utfärda — `Issue`

1. Tjänsten skapar ett syntetiskt eller verksamhetsgodkänt `vdo-object-v1` med nytt UUID, utfärdare, första innehavare och exakt ett auktoritativt register.
2. Utfärdarens privata nyckel signerar objektets domänseparerade hash. Den privata nyckeln lämnar aldrig signeringskomponenten.
3. Tjänsten skapar händelse noll med `operation: "issue"`, signerad av utfärdaren.
4. Den valda adaptern kontrollerar oberoende format, hashar, signaturer och registrets policy innan den atomiskt skriver objekt och händelse.
5. Svaret är `final` först när adapterspårets definierade finalitet uppnåtts. Annars returneras `pending`; klienten får inte visa objektet som slutligt utfärdat.

**Eftervillkor:** `GetHead` returnerar sekvens 0, `GetHistory` exakt en händelse och `GetReceipt` ett kvitto för samma `event_hash`.

### 3.2 Överlåta — `Transfer`

1. Klienten hämtar aktuellt huvud och skapar nästa händelse med `expected_previous_hash` lika med huvudets `event_hash`.
2. Nuvarande innehavare signerar händelsen. Mottagarens publika nyckelreferens blir ny `owner`; självöverlåtelse till en ny nyckel är tillåten för nyckelrotation.
3. Adaptern verifierar signaturen och att aktören fortfarande är innehavare vid den låsta aktuella huvudversionen.
4. Exakt en av två konkurrerande överlåtelser från samma huvud får lyckas. Den andra avvisas med `conflicting_transfer` och skapar ingen händelse.
5. En slutlig överlåtelse ger nytt huvud och nytt registerkvitto. Den gamla händelsen ändras inte.

Mottagargodkännande eller motsignatur ingår inte i version 1; det återstår som ett uttryckligt protokollbeslut innan formatet fryses.

### 3.3 Återkalla — `Revoke`

1. Utfärdaren skapar nästa händelse med aktuellt huvud som föregångare och en maskinläsbar orsakskod; fritext är valfri och ska inte innehålla hemligheter.
2. Utfärdaren signerar händelsen. Adaptern kontrollerar både utfärdaridentitet och aktuellt huvud.
3. Efter slutlig `revoke` är objektet terminalt återkallat. Senare `Transfer` eller ytterligare `Revoke` avvisas med `revoked`.
4. Återkallelsen raderar varken objekt eller historik. Export och historisk verifiering är fortfarande möjliga.

### 3.4 Exportera

1. Exportören läser objekt, fullständig historik, huvud och slutligt auktoritativt kvitto genom `GetObject`, `GetHistory`, `GetHead` och `GetReceipt`.
2. Den kontrollerar att historikens sista händelse är samma huvud som kvittot. Eventuella kompletterande ScooterCoin-ankare märks `role: "anchor"` och ersätter inte det auktoritativa kvittot.
3. Exportören skapar `vdo-proof-v1`, signerar hela beviset och skriver UTF-8-JSON, normalt med filändelsen `.vdo-proof.json`.
4. Ett externt original kan lämnas som separat fil. Det ingår inte i JSON-beviset; dess hash och storlek finns i objektets `payload`.
5. Export misslyckas om det auktoritativa kvittot är `pending` eller `reorged`, om historiken har luckor eller om registeruppgifterna inte matchar objektet.

### 3.5 Verifiera offline

Kommandot är avsett att vara:

```text
vdo verify <bevis.vdo-proof.json> --trust <tillitsarkiv.json> [--payload <fil>] [--signature-policy allow-hybrid|classical-only|require-hybrid]
```

Verifieraren har ingen nätverksklient i sin verifieringsväg. Den kontrollerar:

1. Strikt schema, tillåtna fält, storleksgränser och formatidentifierare.
2. Kanonisering, objekt-hash, händelsehashar, bevis-hash och alla signaturer.
3. Utfärdare, innehavare, register och exportnyckel mot det lokala tillitsarkivet vid respektive händelsetid. Intervallet är `[valid_from, valid_to)`. I tillitsarkiv v2 avvisas en komprometterad nyckel vid och efter `compromised_from`, men inte före den tidpunkten.
4. Komplett historik från sekvens 0, giltiga aktörer, ägarkedja, terminal återkallelse och överensstämmande huvud.
5. Auktoritativt registerkvitto enligt adapterspårets regler samt bevisets egen signatur.
6. Originalfilens hash och storlek om `--payload` används.

Godkänt utfall är **`VALID_AS_EXPORTED`** med `object_id`, `state`, `head_sequence`, `head_event_hash` och `exported_at`. Även ett korrekt bevis för ett återkallat objekt kan vara `VALID_AS_EXPORTED`, men då med `state: "revoked"`; det är inte ett godkännande för fortsatt användning.

Verifieraren ska samtidigt visa: **”Beviset gäller historiken vid exporttiden. Nuvarande registertillstånd har inte kontrollerats.”** Ändrat innehåll, okänd tillitsankare eller felaktigt kvitto ger icke-noll slutkod och aldrig ett godkänt resultat.

## 4. Versionsmärkta format

### 4.1 Gemensam kanonisering och kodning

- Logiskt format är JSON. Kanoniska bytes för hash beräknas med **RFC 8785 JSON Canonicalization Scheme (JCS)** och UTF-8 utan BOM.
- Fältnamn och enumvärden är skiftlägeskänsliga. Version 1 tillåter inga okända fält. JSON-tal får inte vara `NaN` eller oändliga; protokollfält använder heltal, inte flyttal.
- Tidpunkter är RFC 3339 med UTC och exakt millisekundform, exempelvis `2026-12-08T10:15:30.123Z`.
- Hashar, publika nycklar och signaturer kodas med base64url utan padding. Deras råa bytes används i databaser och signaturindata.
- `object_id` och `proof_id` är gemena UUID med 128 bitar från en kryptografiskt säker slumptalsgenerator.
- Text och binära original normaliseras inte tyst. Endast JSON-strukturen kanoniseras; en extern fil hashas byte för byte.

### 4.2 Algoritmidentifierare och agility

| Användning | Obligatorisk identifierare i version 1 | Alternativ identifierare | Regel |
|---|---|---|---|
| Hash | `sha-256` | ingen i första profilen | SHA-256 med 32 råa byte |
| Signatur | `ed25519` | `ecdsa-secp256r1-sha256`, `ed25519-mldsa44-v1` | Den klassiska profilen är oförändrad. Hybridprofilen är ett separat, uttryckligt aktiverat tillägg. |
| JSON-kanonisering | `jcs-rfc8785` | ingen i första profilen | Kanoniseringsmetoden är fast i formatversionen |

Objektets `hash_algorithm` gäller objekt-, händelse-, bevis- och kvitt-hashar i det beviset. Varje signaturpost anger sin egen `suite`, vilket tillåter separata hybridprofiler utan att ändra fältens betydelse. En ny hash- eller signaturprofil kräver nya testvektorer och en uttrycklig verifierarpolicy. Ingen egen kryptografisk primitiv tillåts.

Postkvantalgoritmer används endast i det separata, valfria off-chain-signaturtillägget nedan. De ändrar varken kedjans signaturer eller konsensus.

#### 4.2.1 Valfri hybridsignatur `ed25519-mldsa44-v1`

Alternativ (d) i D08 (se `beslut-som-aterstar.md`) är byggt som en valfri hybridprofil. Standardvärdet är fortfarande `classical`; utan uttrycklig aktivering skapas ingen ML-DSA-nyckel eller ML-DSA-signatur och befintliga objekt, bevis och testvektorer är oförändrade. Den långsiktiga algoritmpolicyn i D08 är fortfarande öppen.

Profilidentifieraren är **`ed25519-mldsa44-v1`**. JSON-fälten är redan versionsmärkta och algoritmbärande, så objekt- och bevisformaten förblir exakt `vdo-object-v1` respektive `vdo-proof-v1`; inget befintligt serialiserat fält har ändrats. Profilens binära layout version 1 är:

```text
public_key = ed25519_public_key[32] || ml_dsa_44_public_key[1312]
signature  = ed25519_signature[64]  || ml_dsa_44_signature[2420]
```

`key_id` beräknas enligt den befintliga regeln som SHA-256 över hela den sammansatta publika nyckeln. Båda signaturerna skapas över exakt samma nya signeringsindata:

```text
hybrid_input = ASCII("vdo-hybrid-signature-v1\0") ||
               ASCII("ed25519-mldsa44-v1\0") || ASCII(key_id || "\0") || original_signature_preimage
```

Den ursprungliga indatan innehåller redan objekt-, händelse-, kvitto- eller bevisdomänen. Därmed binds algoritmprofil, sammansatt nyckelidentitet och syfte till båda signaturerna. En signatur med hybridprofilen är giltig endast om **båda** komponenterna verifierar. Saknad eller ogiltig ML-DSA-komponent ger `invalid_signature`, även om Ed25519-komponenten är giltig. En verifierare utan profilstöd ger `unsupported_algorithm`; den får aldrig falla tillbaka till endast Ed25519.

**Aktivering och verifieringspolicy är separata.** För tjänstens exportsignatur anges `Security:SignatureProfile=ed25519-mldsa44-v1`, en separat Ed25519-nyckel i `Security:ExportPrivateKeyPath` och en separat betrodd ML-DSA-44-nyckel i `Security:MLDsaPrivateKeyPath`. ML-DSA-filen har format `vdo-mldsa-private-key-v1`. `Security:MLDsaProvider=auto` väljer inbyggd .NET-provider när den stöds och annars BouncyCastle. Felaktig/saknad nyckel eller uttryckligen vald provider utan stöd stoppar starten med en konfigurationskod; ingen tyst nedgradering sker. Den sammansatta publika nyckeln måste finnas i det lokala tillitsarkivet för respektive roll. Samma uttryckliga profilaktivering krävs för en register- eller ankarnyckel med hybrid-suite; utan den stoppas starten med `VDO_CONFIG_HYBRID_ACTIVATION_REQUIRED`. Aktiveringen ändrar varken registerlagring eller batchankring.

Både offline-CLI:t och Python-verifieraren har den oberoende policyn `--signature-policy allow-hybrid|classical-only|require-hybrid`. `allow-hybrid` är standard och accepterar både klassiska och hybrida bevis enligt deras egna regler. `classical-only` avvisar varje hybridsignatur, medan `require-hybrid` avvisar varje klassisk signatur; båda policyavvisningarna ger `unsupported_algorithm`. Samma fail-closed-regler och samma policynamn gäller därmed i båda verifierarna.

**Uppmätt plattformsstöd:** Windows 10 x64, .NET-runtime 10.0.16, gav `MLDsa.IsSupported=False`. Därför används den etablerade managed implementationen **BouncyCastle.Cryptography 2.6.2** där, centralt pinnad i `Directory.Packages.props` och licensierad under MIT. Den inbyggda .NET-providern finns bakom samma abstraktion och väljs där `IsSupported` är sant. Python-exporten verifierades oberoende med **cryptography 49.0.0** och dess OpenSSL-backend; cryptography är duallicensierad under Apache-2.0/BSD. Endast Windows 10 x64 har körts i detta arbete. macOS, Linux och andra plattformar har inte verifierats.

Följande storlekar mättes med samtliga kandidater. Exportkolumnerna är base64url utan padding för den sammansatta hybridnyckeln respektive hybridsignaturen, alltså de faktiska JSON-fältens teckenstorlek:

| Parameter | ML-DSA publik/privat nyckel (byte) | ML-DSA-signatur (byte) | Hybrid publik/privat nyckel (rå byte) | Hybridsignatur (rå byte) | Hybrid publik nyckel/signatur (exporttecken) |
|---|---:|---:|---:|---:|---:|
| ML-DSA-44 | 1312 / 2560 | 2420 | 1344 / 2592 | 2484 | 1792 / 3312 |
| ML-DSA-65 | 1952 / 4032 | 3309 | 1984 / 4064 | 3373 | 2646 / 4498 |
| ML-DSA-87 | 2592 / 4896 | 4627 | 2624 / 4928 | 4691 | 3499 / 6255 |

ML-DSA-44 valdes eftersom det ger minst nyckel-, signatur- och exportstorlek och uppfyller den avsedda FIPS 204-säkerhetskategorin utan ett beslutat behov av en större parameteruppsättning. Ett komplett syntetiskt hybridbevis med två händelser och ett minneskvitto mättes till **35 336 byte** i den commitade exportvektorn. Officiell NIST ACVP-KAT för ML-DSA-44 kontrolleras i både BouncyCastle och Python; nycklar för nya tester genereras vid testtillfället och privata nycklar commitas inte.

Skyddet omfattar **nya objekt och bevis som faktiskt signeras med hybridprofilen**. Det gör inte gamla bevis kvantresistenta i efterhand, ändrar inte PostgreSQL- eller Fabric-lagring, batchankring, ScooterCoin-adapter, registerhistorik eller någon kedjas signatur-/konsensusregler. Fristående ML-DSA och alternativ (e) i D08 ingår inte.

### 4.3 `vdo-object-v1`

| Fält | Innehåll och villkor |
|---|---|
| `format` | Exakt `vdo-object-v1`. |
| `object_id` | Unikt UUID; identifieraren, inte en hemlighet. |
| `issuer` | Nyckelreferens för betrodd utfärdare. |
| `owner` | Nyckelreferens för första innehavaren. |
| `created_at` | Utfärdandetid i angivet UTC-format. |
| `claims` | JSON-objekt med certifikatets versionsstyrda verksamhetsdata. |
| `payload` | `null` eller `{media_type, digest, size_bytes}`; `digest` innehåller `algorithm` och `value`. |
| `register` | `{track, network, protocol_version}`; oföränderligt och exakt ett auktoritativt register. |
| `hash_algorithm` | `sha-256` i första profilen. |
| `issuer_signature` | `{suite, key_id, value}` över objektets hash. |

`register.track` är `memory` endast för tester eller `postgresql`, `fabric` respektive `scootercoin`. Nätet är ett installations-ID för SQL, kanal plus genesis-hash för Fabric respektive ett entydigt kedje-ID för ScooterCoin. Ett huvudnätsnamn utan matchande genesis-/kedjeidentifierare räcker inte.

Beräkningarna är definierade över råa bytes, där `||` betyder sammanfogning:

```text
object_hash = SHA256(ASCII("vdo-object-v1\0") || JCS(objekt utan issuer_signature))
issuer_signature = Sign(utfärdare, ASCII("vdo-object-signature-v1\0") || object_hash)
```

`key_id` är `vdo-key:` följt av base64url för SHA-256 av den råa publika nyckeln. Detta ger en stabil lokal identifierare men skapar inte i sig tillit.

### 4.4 Signerad händelse i beviset

Historikposten har `event_version: 1`, inte ett tredje toppnivåformat. Fälten är:

| Fält | Innehåll och villkor |
|---|---|
| `event_version` | Heltalet 1. |
| `sequence` | 0 för `issue`, därefter exakt +1. |
| `operation` | `issue`, `transfer` eller `revoke`. |
| `object_id`, `object_hash` | Måste matcha det inbäddade objektet i samtliga poster. |
| `previous_hash` | `null` vid sekvens 0, annars föregående posts `event_hash`. |
| `actor` | Utfärdare vid `issue`/`revoke`, aktuell innehavare vid `transfer`. |
| `recipient` | Första innehavare vid `issue`, ny innehavare vid `transfer`, `null` vid `revoke`. |
| `occurred_at` | Händelsens deklarerade tid; registerkvittot har egen observationstid. |
| `reason` | `null` eller orsakskod och kort text; obligatorisk orsakskod vid `revoke`. |
| `event_hash` | Hash av posten utan `event_hash` och `signatures`. |
| `signatures` | Minst den obligatoriska aktörens signatur över `event_hash`. |

```text
event_hash = SHA256(ASCII("vdo-event-v1\0") || JCS(post utan event_hash och signatures))
event_signature = Sign(aktör, ASCII("vdo-event-signature-v1\0") || event_hash)
```

En verifierare beräknar ägare genom att spela upp historiken. Den får inte lita på ett separat `owner`-fält som motsäger historiken.

### 4.5 `vdo-proof-v1`

| Fält | Innehåll och villkor |
|---|---|
| `format` | Exakt `vdo-proof-v1`. |
| `proof_id` | Nytt UUID för exporten. |
| `exported_at` | Exporttid i UTC. |
| `object` | Komplett `vdo-object-v1`. |
| `history` | Samtliga händelser från sekvens 0 till exporthuvudet. |
| `head` | `{sequence, event_hash, state, owner}`; `state` är `active` eller `revoked`. |
| `receipts` | Minst ett `final` kvitto med `role: "authoritative"` för huvudet; kompletterande `anchor` är tillåtna. |
| `exporter` | Nyckelreferens för betrodd exportör. |
| `proof_hash` | Hash över beviset utan `proof_hash` och `proof_signature`. |
| `proof_signature` | Exportörens signatur över `proof_hash`. |

Ett registerkvitto innehåller gemensamt `track`, `network`, `protocol_version`, `object_id`, `event_hash`, `sequence`, `role`, `status`, `observed_at`, `details`, `receipt_hash` och `receipt_signature`. `status` är `pending`, `final` eller `reorged`. `details` är adaptertypat och versionsstyrt av `protocol_version`.

```text
receipt_hash = SHA256(ASCII("vdo-receipt-v1\0") || JCS(kvittot utan receipt_hash och receipt_signature))
receipt_signature = Sign(register, ASCII("vdo-receipt-signature-v1\0") || receipt_hash)
proof_hash = SHA256(ASCII("vdo-proof-v1\0") || JCS(beviset utan proof_hash och proof_signature))
proof_signature = Sign(exportör, ASCII("vdo-proof-signature-v1\0") || proof_hash)
```

En registersignatur ersätter inte adapterbeviset: Fabric-detaljer och ScooterCoin-detaljer måste dessutom verifieras enligt sina regler. För SQL är signaturen en operatörsattestation, inte ett oberoende bevis mot en illvillig databasadministratör.

### 4.6 Versionsbyte och gamla verifierare

- Formatidentifierarna är opaka versionsgränser, inte flyttal och inte semantiska versionsintervall.
- En gammal verifierare som möter `vdo-object-v2`, `vdo-proof-v2`, okänd `event_version`, algoritm eller obligatorisk kvittoprotokollversion avvisar med `unsupported_version` eller `unsupported_algorithm`.
- Den får aldrig ignorera okända fält, gissa ny semantik, nedgradera formatet eller verifiera bara en del och visa fullt godkänt.
- En ny verifierare kan stödja flera versioner parallellt. Gamla signaturbytes skrivs aldrig om vid export eller migrering.
- Även bakåtkompatibla tillägg kräver ny version i denna strikta profil. Det förhindrar att två implementationer tolkar samma bytes olika.
- Versionering sker genom nya JSON-scheman, guldvektorer, negativa vektorer och dokumenterade tillits- och utfasningsregler. En algoritm kan fasas ut för nya objekt men behållas för historisk verifiering när policyn tillåter det.
- Tillitsarkivet versionsmärks oberoende av beviset. `vdo-trust-archive-v1` behåller sina exakta fält och semantik. `vdo-trust-archive-v2` lägger till obligatoriskt, nullbart `compromised_from` per nyckel. En nyckel med kompromisstid `T` kan inte auktorisera en händelse vid eller efter `T`; händelser före `T` bedöms fortfarande mot den vanliga giltighetsperioden. Varken v1 eller v2 ändrar serialiserade `vdo-object-v1`- eller `vdo-proof-v1`-bytes.

## 5. Registerkontrakt

### 5.1 Gemensamt gränssnitt

Gränssnittet nedan är språkneutralt. Den delade konformanssviten ska köras **oförändrad** mot varje adapter med endast anslutningskonfiguration och testnycklar utbytta.

```text
Issue(IssueCommand)                         -> CommitResult
Transfer(TransferCommand)                   -> CommitResult
Revoke(RevokeCommand)                       -> CommitResult
GetObject(object_id)                        -> ObjectRecord
GetHistory(object_id, after_sequence, limit) -> HistoryPage
GetHead(object_id)                          -> HeadRecord
GetReceipt(object_id, event_hash)           -> Receipt
Replay(after_cursor, limit)                 -> ReplayPage
```

Det finns avsiktligt ingen `Update` eller `Delete`.

`IssueCommand` innehåller signerat objekt, signerad issue-händelse och `idempotency_key`. `TransferCommand` och `RevokeCommand` innehåller signerad händelse, `expected_previous_hash` och `idempotency_key`. Kommandot lagrar en `request_hash` över hela den kanoniska begäran.

`CommitResult` innehåller `status`, `event_hash`, `sequence` och `receipt`. En adapter får endast returnera `final` när spårets finalitetsvillkor är uppfyllt. Asynkrona spår kan returnera `pending` och låta klienten läsa `GetReceipt`; `pending` är aldrig ett lyckat slutligt skrivresultat.

### 5.2 För- och eftervillkor

| Operation | Förvillkor | Eftervillkor |
|---|---|---|
| `Issue` | Objekt och issue-händelse är kanoniska och giltigt signerade; registret matchar; sekvens 0; objekt-ID och objekt-hash finns inte. Samma idempotensnyckel och `request_hash` får återanvändas. | Objekt och händelse finns atomiskt; huvudet är sekvens 0; kvitto kan hämtas. Exakt samma återförsök returnerar ursprungligt resultat utan ny händelse. |
| `Transfer` | Objektet finns och är aktivt; `expected_previous_hash` är aktuellt huvud; aktören är aktuell innehavare; sekvens och föregångare stämmer; signaturen är giltig. | Exakt en ny händelse och ny innehavare. Gamla händelser är oförändrade. Vid konkurrens finns bara vinnarens händelse. |
| `Revoke` | Objektet finns och är aktivt; förväntat huvud stämmer; aktören är objektets utfärdare; orsakskod och signatur är giltiga. | En terminal revoke-händelse finns. Alla senare skrivningar avvisas med `revoked`. |
| `GetObject` | Objekt-ID är giltigt. | Samma kanoniska objekt som vid `Issue`, eller `not_found`. |
| `GetHistory` | Objektet finns; sidgränser är giltiga. | Stigande, luckfri historik. Upprepad läsning av ett redan slutligt intervall ger samma bytes. |
| `GetHead` | Objektet finns. | Aktuell sekvens, hash, ägare/status och kvittostatus. Inga dolda grenar räknas som huvud. |
| `GetReceipt` | Objekt och händelseidentifierare är giltiga. | Kvitto för exakt händelse med `pending`, `final` eller `reorged`; aldrig ett kvitto för en annan hash. |
| `Replay` | Markör och gräns är giltiga. | Stabil registerordning och ny markör. Samma avslutade intervall kan spelas om utan bortfall eller dubbletter. |

Alla skrivadaptrar måste själva kontrollera signatur och tillståndsregler, även om tjänsten redan gjort det. En idempotensnyckel som återanvänds med annan `request_hash` ger `idempotency_conflict`.

### 5.3 Konkurrens och finalitet

Två olika `Transfer` med samma `expected_previous_hash` behandlas som en konkurrens om ett enda tillstånd:

1. Registret serialiserar dem mot objektets aktuella huvud.
2. Den första slutliga överlåtelsen flyttar huvudet.
3. Den andra kontrolleras på nytt mot det nya huvudet och avvisas med `conflicting_transfer`, aktuellt huvud i säkra feldetaljer och **ingen** append.
4. En återupprepad begäran med samma idempotensnyckel och `request_hash` returnerar däremot ursprungliga vinnarresultatet.

**Final betyder inte samma tillitsnivå i alla spår:**

- SQL: skrivtransaktionen är committad och läsbar för efterföljande läsare i samma auktoritativa databas. Replikerings- eller disaster-recovery-garanti anges separat.
- Fabric: transaktionen finns i ett validerat, committat block på rätt kanal enligt Fabric:s ordering- och valideringsmodell.
- ScooterCoin: konfigurerat bekräftelsedjup har uppnåtts. Detta är en operationell, probabilistisk finalitet som kan bli `reorged`; den är inte absolut.
- Minnesadaptern använder `final` omedelbart men ger endast testgaranti och inget beständigt bevis.

### 5.4 Fel taxonomi

Adaptrar mappar interna fel till dessa stabila koder och läcker inte SQL-text, peer-svar, stackspår eller hemligheter:

| Kod | Betydelse | Återförsök |
|---|---|---|
| `already_exists` | Objekt eller händelse kolliderar utan matchande idempotens. | Nej utan nytt kommando. |
| `not_found` | Objekt, händelse eller kvitto saknas. | Endast om väntan är avsiktlig. |
| `invalid_object`, `invalid_event` | Schema, kanonisering, hash eller sekvens är fel. | Nej. |
| `invalid_signature` | Kryptografisk signatur eller nyckelbindning är fel. | Nej. |
| `wrong_owner` | Transfer signerades inte av aktuell innehavare. | Nej utan rätt aktör/huvud. |
| `revoked` | Objektet är terminalt återkallat. | Nej. |
| `stale_head` | Föregångare/huvud är inaktuellt för annan operation än förlorande transfer. | Läs huvud och skapa ny signerad händelse. |
| `conflicting_transfer` | Annan transfer vann från samma huvud. | Endast som ny, medveten transfer från nytt huvud. |
| `idempotency_conflict` | Samma nyckel har annan `request_hash`. | Nej; hämta ursprungligt resultat. |
| `not_final` | Kvitto eller skrivresultat är ännu inte slutligt. | Ja, begränsat. |
| `register_unavailable` | Register eller nödvändig komponent kan inte nås lokalt. | Ja, med backoff och samma idempotensnyckel. |
| `policy_denied` | Register- eller medlemspolicy nekar åtgärden. | Nej utan policyändring. |
| `unsupported_version`, `unsupported_algorithm` | Verifieraren saknar uttryckligt stöd. | Nej. |
| `internal` | Oväntat fel utan säkrare klassificering. | Endast efter diagnos. |

## 6. Registerspår

### 6.1 SQL — PostgreSQL först

**Styrning:** installationens ägare styr databas, schema, backup och kvittosigneringsnyckel. Det är en privat operatörsmodell, inte flerpartskonsensus.

**Protokoll och nät:** `vdo-sql-register-v1`; `network` är ett installationsunikt UUID. MySQL och SQL Server använder samma kontraktsversion men egna profil- och drivrutinsuppgifter i kvittodetaljerna.

**Bevisgaranti:** Ett slutligt SQL-kvitto intygar att den auktoritativa installationen hade huvudet vid observationen. Signerad historik gör efterhandsändringar upptäckbara för den som har tidigare hashar, men hindrar inte en administratör från att ersätta både databas och kvittosigneringsnyckel. Offlinebeviset är därför operatörsberoende.

#### Logiskt schema

| Tabell | Viktiga kolumner | Obligatoriska regler |
|---|---|---|
| `vdo_objects` | `object_id`, `object_hash`, `canonical_object`, `register_network`, `head_sequence`, `head_event_hash`, `owner_key_id`, `state`, `created_at` | PK på `object_id`; unik `object_hash`; unik `(register_network, object_id)`; huvudkolumnerna är en muterbar pekare, aldrig historik. |
| `vdo_events` | `register_sequence`, `object_id`, `sequence`, `event_hash`, `previous_hash`, `operation`, `canonical_event`, `recorded_at` | Global PK/markör på `register_sequence`; unik `(object_id, sequence)`; unik `event_hash`; FK till objekt; `sequence >= 0`; issue har sekvens 0 och null-föregångare, övriga har föregångare. |
| `vdo_idempotency` | `idempotency_key`, `request_hash`, `operation`, `object_id`, `result_event_hash`, `created_at` | PK på nyckeln; samma nyckel kan inte kopplas till annan `request_hash`; resultatet är återuppspelbart. |
| `vdo_receipts` | `object_id`, `event_hash`, `status`, `canonical_receipt`, `observed_at` | PK `(object_id, event_hash)`; endast ett auktoritativt slutkvitto per objekthuvud i SQL-spåret. |

Ytterligare databasregler:

- En deferrbar FK eller motsvarande kontroll binder `(object_id, previous_hash)` till en tidigare händelse i samma objekt. En `CHECK` och sekvenstrigger stoppar ogiltig första händelse.
- En trigger avvisar `UPDATE` och `DELETE` på `vdo_events`. Applikationsrollen har endast `INSERT` och `SELECT` på historiktabellen; schemaroll och migrationsroll är separata.
- `vdo_objects.head_*`, `owner_key_id` och `state` får bara ändras i samma transaktion som en ny händelse. De är härledda pekare och kan byggas om från historiken.
- Index finns på `(object_id, sequence)`, `event_hash`, `register_sequence` och idempotensnyckel. Råa claims indexeras inte som standard.

#### Transaktionsgränser

1. Alla skrivningar använder **`SERIALIZABLE`**. Objektrad låses med `SELECT ... FOR UPDATE` vid transfer/revoke; issue använder unika constraints och samma serialiserbara transaktion.
2. Inom låset läses aktuellt huvud, ägare och status på nytt. Signatur, föregångare, sekvens och idempotens kontrolleras före append.
3. Händelseinfogning, huvuduppdatering, idempotensresultat och kvitto committas atomiskt.
4. PostgreSQL-fel `40001` och `40P01` mappas till en begränsad omkörning med samma idempotensnyckel. Efter omkörning kan en förlorande transfer korrekt bli `conflicting_transfer`.
5. En huvuduppdatering har villkoret att gammalt huvud fortfarande matchar. Noll uppdaterade rader är aldrig ett lyckat resultat.
6. Replikering till en sekundär ändrar inte definitionen av final om inte ett separat beslut kräver synkron replikkvitto.

#### Senare MySQL- och SQL Server-kvalificering

Samma C#-kontrakt, JSON-testvektorer och konformanssvit används utan ändrade förväntningar. Varje motor får egna migrationer, drivrutiner och integrationstester för:

- unika constraints och FK-regler,
- append-only-skydd med minsta databasrättigheter,
- verklig låsning och vald isolation, inte enbart dokumenterad isolation,
- två samtidiga transfers från samma huvud,
- idempotens vid timeout och omkörning,
- motorns felkoder för deadlock/serialiseringsfel,
- backup, återställning och replay från tom databas.

En motor godkänns inte genom att enhetstester med minnesadaptern passerar. Eventuella motoravvikelser måste lösas utan att ändra kontraktets felkoder eller acceptansfall.

### 6.2 Hyperledger Fabric — separat flerpartsspår

**Styrning:** De organisationer som definierar kanalens MSP, orderertjänst, chaincode-livscykel och endorsementpolicy styr gemensamt registret. Ingen enskild applikationsserver är auktoriteten.

**Protokoll och nät:** `vdo-fabric-chaincode-v1`; `network` binder kanal-ID och kanalens genesis-blockhash. Kvittot anger dessutom chaincode-namn/version och godkänd chaincode-pakethash.

**Bevisgaranti:** Ett auktoritativt kvitto innehåller `txid`, kanal, blocknummer, blockhash, valideringskod, committade org-attester, endorsementorgar och chaincode-version. Tillitsarkivet innehåller aktuella och historiska MSP-ankare. Beviset visar att ett visst tillstånd committats enligt den konfigurerade policyn; det bevisar inte att alla organisationer är oberoende eller att off-chain-original är sanna.

#### Chaincodegräns

Chaincode är den enda vägen som får ändra objektnyckeln i world state. Den ska:

- ta emot exakt samma kanoniska kommandon som registerkontraktet,
- kontrollera format, hashar, signaturer, registerbindning, aktör, sekvens och idempotens deterministiskt,
- läsa aktuellt huvud i samma transaktionssimulering och låta Fabric MVCC avvisa konkurrerande skrivningar,
- avvisa skrivning efter `revoke`,
- returnera identiska deterministiska resultat till alla endorsers,
- aldrig göra nätverksanrop, läsa väggklocka eller använda icke-deterministisk slump,
- lagra objekt- och händelsebytes eller deras minsta nödvändiga hashbundna representation utan privata nycklar.

Applikationen signerar inte om chaincode-resultat. Den samlar endorsement, skickar till ordering och observerar validerad commit. MVCC-konflikt efter en konkurrerande transfer mappas till `conflicting_transfer`; ursprungligt idempotency-tx ger ursprungligt resultat.

Medlemskap och endorsementpolicy måste namnge vilka organisationer som får utfärda, överlåta, återkalla och uppgradera chaincode. En rekommenderad start för syntetiska tester är minst två organisationer där båda måste endorsera objektöverlåtelser. Detta är ingen produktionspolicy. Känsliga claims placeras antingen utanför kedjan med hash eller i en uttryckligen beslutad private-data-collection; publik kanaldata får aldrig innehålla original eller privata nycklar.

### 6.3 ScooterCoin — fristående opt-in

**Styrning:** ScooterCoin-nätets befintliga deltagare styr kedjan. Den som driver en Verik-installation styr endast sin externa tolkning och sina nycklar. Plattformen ändrar inte kedjans konsensus, plånbok eller staking.

**Nät och protokoll:** Alla tester använder `scootercoin-simnet`. Ett framtida verkligt nät måste bindas med explicit kedje-/genesisidentifierare och dokumenterad nodversion; ingen sådan extern kontroll görs här. Protokollen är två åtskilda varianter:

- `vdo-scootercoin-anchor-v1` för hashkvitto,
- `vdo-scootercoin-transfer-v1` för klientvaliderad objektutgång.

**Garanti:** Kedjan kan bevisa att vissa bytes eller en objektutgång fanns i ett block vid ett visst djup. Den validerar inte certifikatets claims, utfärdarpolicy eller hela objektmodellen. Den externa klientverifieraren måste därför kontrollera både `vdo-proof-v1` och kedjedelarna.

#### A. Hashkvitto/ankare

Ett ankare fäster exempelvis objektets aktuella `head_event_hash` i en `OP_RETURN`-dataoutput. Kedjans normala standardpolicy tillåter högst 80 byte data och en dataoutput per standardtransaktion, vilket är tillräckligt för versionsprefix och en 32-byte hash.

Kvittoets `details` innehåller rå transaktion, `txid`, outputindex, blockheader, blockhash, blockhöjd, Merkle-gren, bekräftelsedjup och observerad kedjetips-hash. Offlineverifieraren kontrollerar txid, outputens protokollprefix/hash och Merkle-bindningen till headern. Bekräftelsedjup kan inte kontrolleras mot framtida kedja offline och redovisas därför endast som observation vid exporttiden.

Ett ankare har `role: "anchor"` när objektets auktoritativa register är SQL eller Fabric. Det bevisar då endast att huvudhashen fästes, inte att överlåtelsen vann ett SQL-/Fabric-kontrakt. Ett rent ankare får inte ensamt utgöra `role: "authoritative"` för en klientvaliderad objektöverlåtelse.

P16 tillåter även det separata kvittoprotokollet `vdo-postgresql-scootercoin-anchor-v1` i `receipts`. On-chain-formatet
är fortfarande `vdo-scootercoin-anchor-v1`, men dess 32-byte commitment är roten till ett ordnat Merkle-träd över ett
SQL-batchintervall. Det nya kvittots versionsfält anger den utökade off-chain-semantiken med händelsegren, batchrot,
transaktion och blockgren. `vdo-proof-v1` ändras inte eftersom dess befintliga samling av kompletterande ankare används.
Batchgarantin gäller blockheaderobservationen vid exporttiden, inte aktuell bästa kedja eller ägande. Drift- och
återställningsreglerna finns i [PostgreSQL-batchankring](drift/postgresql-ankring.md).

#### B. Klientvaliderad transfer med objektutgång

Detta är ett separat experimentellt spår, inte en rekommendation om huvudnät:

1. `Issue` skapar en unik, markerad objektutgång och ett issue-kvittot.
2. `Transfer` spenderar den nuvarande objektutgången och skapar exakt en efterföljande objektutgång till mottagarens script, med samma objekt-ID och nya händelsehashen.
3. Klienten spelar upp UTXO-linjen från issue och kontrollerar de externa signaturerna och händelsereglerna. Kedjans scripts förstår inte hela certifikatsemantiken.
4. `Revoke` skapar en terminal markerad händelse enligt den versionsstyrda klientregeln; den får inte misstolkas som en betalning eller bränning av valuta.
5. Endast denna variant kan vara objektets auktoritativa ScooterCoin-register. En ändrad tolkningsregel kräver ny protokollversion och oberoende verifiering.

Objektutgångar ska vara tekniskt och administrativt åtskilda från betalningar och staking:

- separat syntetisk plånbok/datakatalog och separata testnycklar,
- inga nycklar från andra roller och ingen ändring av nodens stakinginställning,
- inga automatiska tillgångsöverföringar eller saldoflyttar,
- ingen antagen staking för specialscript; plånbokens staking antas vara begränsad till P2PK/P2PKH,
- ingen blandning av objektmarkör och betalningsbelopp i API eller användartext,
- inga riktiga avgifter, adresser eller medel i denna arkitekturs syntetiska tester.

#### Syntetiska utvärderingsfall

| Fall | Indata i simulatorn | Förväntat och separat observerat utfall |
|---|---|---|
| Objektutgång | Issue A följt av transfer A till B. | Exakt en giltig aktiv objektutgång; A→B-linje och signaturhistorik stämmer; vanliga betalnings- och stakingposter är oförändrade. |
| Dubbel utgift/konflikt | Två olika transfers spenderar samma A-utgång till B respektive C. | Mempool/kedja tillåter inte båda i samma giltiga historik; klienten väljer inte godtyckligt mottagare. Den förlorande registervarianten ger `conflicting_transfer` eller `reorged`, aldrig två aktiva huvuden. |
| Samma händelse två gånger | Samma signerade transfer och idempotensnyckel skickas två gånger. | Samma tx/kvitto eller ett entydigt dubblettresultat; ingen extra objektutgång eller extra historikpost. |
| Fel signatur | Transfer till B ändras efter signering. | Klientverifieringen avvisar även om transaktionens monetära script vore giltigt. |
| Ankare ändras | `OP_RETURN`-hashen byts. | Tx/Merkle-kontroll eller huvudhashkontroll misslyckas; ankaret säger inget om ägare. |
| Reorg före export | Blocket med transfer A→B ersätts av en gren utan transfern. | Kvittot blir `reorged`; export nekas och A återstår enligt den nya kanoniska observerade historiken. |
| Reorg efter export | Ett tidigare `final` bevis förlorar sitt block efter export. | Offlineverifieraren visar fortfarande endast `VALID_AS_EXPORTED`, medan en senare online-omprövning markerar `reorged`; inget påstående om evig finalitet görs. |
| Återställning | Simulerad plånbok/index återställs från backup och spelar upp kedjan. | Samma objektutgång, huvud och historik rekonstrueras; inga transaktioner skapas automatiskt. |

## 7. Replay, backup, återställning och omorganisation

Inget registerspår är kvalificerat utan automatiserade återställningsprov. Ett lyckat backupjobb räcker inte.

### Gemensamma grindar

1. **Replay:** Exporterade kanoniska objekt/händelser spelas in i en tom lokal registerinstans. `Replay` ger samma händelsehashar, huvud och fel vid ogiltiga grenar.
2. **Backup:** Objekt, historik, idempotensdata, kvitton, konfiguration och nödvändiga publika tillitsuppgifter ingår. Privata testnycklar hanteras separat och krypterat; inga riktiga nycklar används.
3. **Återställning:** En ny tom miljö återställer backupen. Två oberoende återställningar ger samma hashade slutresultat och inga dubletter vid upprepad restore/replay.
4. **Registeromorganisation/fork-test:** Varje spår ska genom en testkrok kunna återställa ett tidigare läge och mata in en konkurrerande huvudhistorik. Verifierare och exportör får inte blanda grenar eller behålla falsk finalitet.
5. **Avbrott:** Process eller register stoppas före och efter commit. Samma idempotensnyckel ger antingen ursprungligt resultat eller säkert avvisande, aldrig två olika slutliga händelser.

### Spårspecifika villkor

| Spår | Backup och replay | Omorganisation eller motsvarande obligatoriskt test |
|---|---|---|
| PostgreSQL | Basbackup plus WAL/PITR eller motsvarande konsekvent dump; restore till tom databas; replay av export och kontroll mot huvudhash. | SQL har inga naturliga blockkedjereorgar. Testa restore till tidigare huvud, försök att återanvända gammalt kvitto samt divergerande efterhandsinsert. Det ska upptäckas genom huvud-/historikhash; committad transaktion får inte visas som återkallad av en vanlig rollback. |
| Fabric | Orderer-/peer-data, kanalartefakter, MSP-konfiguration och chaincode-version säkerhetskopieras enligt lokal testdesign; en ny peer replayar kanalen till samma huvud. | Validerat committat block antas inte reorgas som en PoS-kedja. Testa ogiltig/valideringsfelaktig tx, ospelad endorseringsimulering, återställd peer och inkonsekvent försökt kanal/genesis. Fel kanal eller ogiltigt block ska stoppa auktoritativt godkännande. |
| ScooterCoin | Separat simulerad plånbok, eventuella descriptors/scripts och index backas upp; ny tom nod/indexerare spelar upp från simnet-genesis. | Riktig simulerad kedjeomorganisation med konkurrerande grenar både före och efter konfigurerat djup. Kvitto ska övergå till `reorged`, export stoppas och klienten ska inte gissa ägare vid otillräcklig historik. |

För en eventuell framtida, liten frivillig huvudnätsprövning krävs dessutom ett separat, uttryckligt beslut efter granskade resultat från samtliga ScooterCoin-prov. Denna arkitektur är inte ett sådant beslut.

## 8. Hotmodell

| Hot | Gemensamt skydd | SQL | Fabric | ScooterCoin | Vad som inte skyddas |
|---|---|---|---|---|---|
| Förfalskat objekt eller bevis | Domänseparerade hashar/signaturer, strikta format och externt tillitsarkiv. | Exportörs- och registerkvitto kontrolleras. | MSP/endorsement och blockuppgifter kontrolleras dessutom. | Transaktion, Merkle-gren, header och klientregler kontrolleras dessutom. | En stulen men betrodd nyckel kan signera falska påståenden. Claims sanning och extern fils innehållsriktighet bevisas inte kryptografiskt. |
| Ändrat bevis | Objekt-, händelse-, kvitto- och bevis-hash binder hela exporten. | Ändring av huvud/kvitto upptäcks. | Ändrad block-/tx-bindning upptäcks. | Ändrad output, Merkle-gren eller händelse upptäcks. | Angripare kan skapa ett helt nytt bevis med egna obetrodda nycklar; därför är tillitsarkivet avgörande. |
| Replay av gammal transfer | Sekvens, `previous_hash`, aktuell ägare och idempotensnyckel. | Radlås, serialisering och unika constraints. | MVCC, chaincode och kanalbindning. | UTXO-spend och kedje-ID; reorg måste hanteras separat. | En gammal komplett export kan fortfarande presenteras som historisk. Därför visas alltid exporttid och ingen aktuell garanti. |
| Konkurrerande transfer | Exakt ett auktoritativt huvud och `conflicting_transfer`. | Atomisk först-vinner-transaktion. | En committad MVCC-vinnare. | En kanonisk UTXO-gren i taget, med reorgstatus. | En klient kan underteckna två konflikter; systemet förhindrar inte att signaturen skapas, bara att båda blir auktoritativt giltiga samtidigt. |
| Illvillig registeroperatör | Signerad historik och exporterade hashar gör vissa ändringar synliga. | **Skyddar inte fullt ut.** DBA kan radera eller ersätta databas och kvittosignerare. Externa periodiska ankare kan förbättra upptäckten. | Kräver kontroll över tillräcklig del av endorsement/ordering och MSP enligt policy; verifieraren kontrollerar kanal. | Konsensus-/nätmajoritet och klientvalideringsgränser är separata; enskild tjänst kan inte ensam skriva om blockhistorik. | Tillgänglighet, censur, total radering och bakåtdatering kan inte lösas enbart av signaturer. |
| Förlorad innehavarnyckel | Ingen osignerad återställning. Utfärdaren kan återkalla enligt policy. | Samma. | Medlemspolicy kan dokumentera administrativ återkallelse men inte förfalska ägare. | Förlorad UTXO-nyckel kan inte flytta objektutgången. | Utan förutbestämd recovery kan objektet bli permanent oöverlåtbart. Ingen automatisk återtagande ingår. |
| Nyckelrotation | Innehavare roterar genom signerad `Transfer` till ny nyckel. Historik bevarar gamla nycklar och tider. | Tillitsarkiv och kvittosigneringsnyckel versioneras. | MSP- och chaincodeuppgradering har egen styrning. | Ny mottagaradress/script och kedje-ID; plånboksbackup måste täcka nya nycklar/scripts. | Utfärdarrotation, root-byte och komprometterad root kräver separat styrningsbeslut. En rotation skyddar inte redan stulna gamla nycklar före rotationen. |
| Skadlig eller felaktig tid | UTC-format, händelsetid och separat observationstid. | Databastid är operatörsdata. | Chaincode använder inte icke-deterministisk klocka. | Blocktid är kedjedata och inte exakt verklig tid. | Ingen oberoende tidsstämpelmyndighet eller exakt verklig händelsetid ingår. |

### Nyckelförlust och rotation i praktiken

- **Innehavare:** normal rotation är en `Transfer` från gammal till ny nyckel. Om den gamla nyckeln är förlorad kan den inte signera. Ett framtida recoveryförfarande måste vara ett nytt versionsstyrt protokollbeslut, inte en databasadministratörs manuella ändring.
- **Utfärdare:** gamla utfärdarsignaturer verifieras mot den historiska nyckel som var giltig vid händelsetiden. För historisk offlineuppspelning kan en senare revoke använda en ny utfärdarnyckel endast när den gamla nyckelns arkiverade `successor`-kedja leder till den nya och den nya är behörig vid revoke-tiden. Ett root-byte får inte tyst göra gamla bevis ogiltiga eller ge nyckeln rätt att skriva om historik. Registeradaptrarnas skrivväg utan tillitsarkiv omfattas inte av denna utökade offlinepolicy.
- **Register/exportör:** rotation sker genom tillitsarkiv med `valid_from`, `valid_to` och vid behov efterträdare. Offlineverifieraren behöver både gamla och nya publika uppgifter; varje kvitto/export behåller sin ursprungliga signatur och bedöms vid sin egen observation-/exporttid. Signerade rotationskvitton och automatisk distribution är inte implementerade.
- **Kompromettering:** markera nyckeln med `compromised_from` i tillitsarkiv v2 och återkalla berörda objekt efter en dokumenterad policy. Signaturen avvisas vid och efter den angivna kompromisstiden `T`, men inte före `T` om den vanliga giltighetsperioden är uppfyllt. En nyckelkompromettering är inte samma sak som att objektets hela historik är falsk; verifieringsresultatet ska ange vilken policytid som används.

## 9. Implementationsspråk och repolayout

### 9.1 Val: C#/.NET för kärnan

**Kärnbibliotek, registerkontrakt, PostgreSQL-adapter, tjänst och offline-CLI är skrivna i C# på .NET.** Repot pinnar sin SDK i `global.json`; SDK-, målramverks- och runtimevärden ska kontrolleras tillsammans.

Motivering:

- C# ger ett uttryckligt delat interface för konformanssviten, starka DTO:er för strikta format och en naturlig väg till ASP.NET Core-tjänst och paketerad lokal CLI.
- Npgsql och etablerade kryptografiska API:er gör PostgreSQL, Ed25519/P-256 och Windows-/Linux-drift hanterbara utan att införa en andra kärnruntime.
- Samma verifierarbibliotek kan användas av tjänst, CLI och tester, vilket minskar risken för två olika tolkningar av bevis.
- Python är ett rimligt alternativ för snabba verktyg men skulle ge en andra stack bredvid .NET-tjänstemodellen och svagare statisk kontraktstypning. Python bör därför användas för hjälpverktyg, inte som andra implementation av kärnprotokollet.

En oberoende verifierare i annat språk kan vara värdefull senare, men ska bygga på samma guldvektorer. Fabric-chaincode kan behöva Go i sin egen adaptërgräns; det ändrar inte valet av C# för kärnan. Demonstrationsgränssnittet bör vara enkel HTML/JavaScript serverad av .NET utan ytterligare obligatorisk frontendstack.

### 9.2 Kataloglayout

```text
/
  README.md
  global.json
  Vdo.slnx
  docs/
    arkitektur.md
    protokoll/
    drift/
  src/
    Vdo.Core/                    # objekt, bevis, historik och kanonisering
    Vdo.Crypto/                  # signaturer, nycklar och algoritmprofiler
    Vdo.Register.Abstractions/   # kontrakt, fel taxonomi och kvittotyper
    Vdo.Register.Memory/         # beständighetsfri referens för tester
    Vdo.Register.PostgreSql/     # Npgsql, SQL-migrationer och kvitton
    Vdo.Register.Fabric/         # separat adaptrspår
    Vdo.Register.ScooterCoin/    # ankare och klientvaliderad simulering
    Vdo.Register.ScooterCoin.Node/ # RPC-klient mot nod, endast ankring
    Vdo.Service/                 # ASP.NET Core API och export
    Vdo.Cli/                     # offlineverifierare, inga nätverksanrop i verify
    Vdo.DevCli/                  # utvecklarverktyg med syntetiska nycklar
    Vdo.Demo/                    # syntetiskt demonstrationsgränssnitt
  chaincode/
    fabric/                      # Go-chaincode för Fabric-spåret
  tests/
    Vdo.Core.Tests/
    Vdo.Crypto.Tests/
    Vdo.Register.Conformance/    # oförändrad svit för alla adaptrar
    Vdo.Register.Memory.Tests/
    Vdo.Register.PostgreSql.Tests/
    Vdo.Register.Fabric.Tests/
    Vdo.Register.ScooterCoin.Tests/
    Vdo.Service.Tests/
    Vdo.Cli.Tests/
    Vdo.Acceptance.Tests/
  test-vectors/
    vdo-object-v1/
    vdo-proof-v1/
    registers/
  deploy/
    local/                       # endast lokala, syntetiska testmiljöer
  scripts/
  tools/
    pyverify/                    # oberoende offlineverifierare i Python
```

### 9.3 Teststrategi

1. **Guldvektorer:** Små kanoniska objekt och bevis med exakta hashar/signaturer. Minst en vektor per signaturalgoritm.
2. **Negativa formatprov:** Okänt fält, version, algoritm, fel Unicode/JSON-form, dubblettfält, fel base64url, trasig signatur och manipulerad kanonisk ordning.
3. **Egenskapsprov:** Samma logiska JSON kanoniseras till samma bytes; historik kan inte ha luckor, fel föregångare eller transfer efter revoke.
4. **Konformanssviten:** Samma tester mot minne, PostgreSQL, Fabric och ScooterCoin-simulatorn. Inga adapterspecifika `Skip` för kärnkraven.
5. **Race-tester:** Verklig samtidighet och barriärer, inte två sekventiella anrop som kallas parallella. Exakt en transfer vinner.
6. **Offlineprov:** Tjänst och register stoppas innan CLI:t startar; testet kontrollerar även att verify-vägen inte öppnar nätverkssocket.
7. **Sabotageprov:** Ändra var och en av claim, mottagare, händelsehash, kvittohash och bevis-signatur. Alla ska ge icke-noll slutkod.
8. **Återställningsprov:** Restore till tom miljö, replay två gånger och jämför hashat resultat. ScooterCoin kör dessutom reorg-scenarierna ovan.
9. **Långsiktig kompatibilitet:** Gamla testvektorer kvarstår när nya formatversioner införs. En gammal verifierare testas uttryckligen mot nyare version och måste avvisa säkert.
10. **Slutacceptans:** Utfärda, överlåta, exportera, verifiera utan tjänsten, ändrat bevis nekas och konkurrerande överlåtelse nekas med samma indata och observerbara utfall i varje körning.

## 10. Samstämmighetsregler för fortsatt arbete

Följande namn får inte ändras i ett implementationspaket utan ett nytt arkitekturbeslut:

- Format: `vdo-object-v1`, `vdo-proof-v1`.
- Registeroperationer: `Issue`, `Transfer`, `Revoke`, `GetObject`, `GetHistory`, `GetHead`, `GetReceipt`, `Replay`.
- Historikoperationer: `issue`, `transfer`, `revoke`.
- Hash/algoritmer: `sha-256`, `ed25519`, `ecdsa-secp256r1-sha256`, `ed25519-mldsa44-v1`, `jcs-rfc8785`.
- Adapterprotokoll: `vdo-sql-register-v1`, `vdo-fabric-chaincode-v1`, `vdo-scootercoin-anchor-v1`, `vdo-scootercoin-transfer-v1`; `vdo-memory-register-v1` endast för tester.
- Offlineutfall: `VALID_AS_EXPORTED`; konkurrensfel: `conflicting_transfer`.

Öppna val som inte är frysta samlas i `beslut-som-aterstar.md`.

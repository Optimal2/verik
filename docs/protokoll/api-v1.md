---
title: "Tjänste-API v1"
date: 2026-12-08
status: "Implementerad lokal profil för syntetiska prov"
---

# Tjänste-API v1

## 1. Avgränsning och transport

API:t exponerar utfärdande, överlåtelse, återkallelse, läsning och signerad export enligt
`docs/arkitektur.md`. Objekt, händelser, kvitton och bevis använder `vdo-object-v1`,
`event_version: 1` och `vdo-proof-v1` oförändrade. Dokumentbytes och privata nycklar skickas inte.

Standardadress är `http://127.0.0.1:5080`. Alla svar är UTF-8-JSON. Ett bevis returneras som
`application/json` med ett förslag till filnamn `<objekt-id>.vdo-proof.json`.

Alla `/v1`-anrop kräver den lokala utvecklaridentifieringen:

```text
X-Vdo-Development-Key: synthetic-local-development
```

`/health` är anonymt. Utvecklarschemat heter `VdoDevelopment` och får inte användas i Production;
tjänsten vägrar då att starta. Detta är inte produktionsautentisering, tenantisolering eller en
behörighetsmatris.

En skrivbegäran måste ha `Content-Type: application/json`. Endast ett utelämnat charset eller `charset=utf-8`
accepteras; annan eller saknad medietyp ger `415 unsupported_media_type`. HTTP-gränserna konfigureras samlet
under `HttpLimits` och kontrolleras före modell-läsning och registeranrop:

| Nyckel | Standard | Tillåtet konfigurationsintervall | Överträdelse |
|---|---:|---:|---|
| `MaxBodyBytes` | `16777216` (16 MiB) | 1–16777216 byte | `413`, `invalid_object` vid issue och `invalid_event` vid transfer/revoke |
| `MaxJsonDepth` | `64` | 1–64 nivåer | `400`, samma operationsspecifika kod |
| `MaxStringLength` | `65536` | 1–1048576 tecken per JSON-sträng eller fältnamn | `400`, samma operationsspecifika kod |
| `MaxCollectionSize` | `1024` | 1–10000 poster per JSON-objekt eller array | `400`, samma operationsspecifika kod |
| `TimeoutSeconds` | `30` | 1–300 sekunder | `408 internal` |

Standardtimeout är alltså 30 sekunder. Klientens avbrott och serverns timeout avbryter registeranrop genom
`CancellationToken`. Ett timeout-svar följer samma Problem Details-format som övriga fel. Ogiltiga gränsvärden
stoppar starten med `VDO_CONFIG_HTTP_LIMIT_INVALID`; tjänsten höjer aldrig formatens maxima tyst.

## 2. Autentisering, idempotens och samtidighet

Samtliga `POST`-anrop kräver exakt en `Idempotency-Key`-header med 1–256 tecken, utan inledande eller
avslutande blanksteg. Nyckeln ingår i registrets kanoniska `request_hash`; den finns därför inte som
extra fält i JSON-brödtexten.

- Samma nyckel och exakt samma logiska kommando returnerar ursprungliga resultatet utan ny händelse.
- Samma nyckel med annat kommando ger `409` och `idempotency_conflict`.
- Klienten ska använda ett nytt unikt värde för varje ny avsiktlig operation.
- Ett nätverksavbrott får följas av ett begränsat återförsök med samma nyckel och samma kommando.

Transfer och revoke binder `expected_previous_hash` till det huvud som klienten signerade. Två olika
transfers från samma huvud serialiseras av registret: en ger `201`, den andra `409` med
`conflicting_transfer`. Förloraren skapar ingen händelse. En medveten ny transfer måste läsa det nya
huvudet, bygga en ny händelse och signera den. `stale_head` används för andra operationer med gammalt
huvud. Efter `revoke` ger alla senare skrivningar `409` med `revoked`.

## 3. Hälsa och aktiv adapter

### `GET /health`

Anonym liveliness-kontroll. Den gör inget registeranrop och bevisar inte att registret är tillgängligt.

```text
HTTP/1.1 200
```

```json
{"status":"ok"}
```

### `GET /v1/register`

Visar installationens enda aktiva adapter och dess finalitetsregel. Ingen annan adapter väljs tyst.

```json
{
  "adapter": "memory",
  "track": "memory",
  "network": "synthetic-memory-local",
  "protocol_version": "vdo-memory-register-v1",
  "finality_rule": "Immediate in-process commit; synthetic test guarantee only; no persistence.",
  "persistent": false
}
```

`200` returneras. Okänd adapter eller ogiltig adapterkonfiguration är ett startfel, inte ett HTTP-svar.

## 4. Utfärda objekt

### `POST /v1/objects`

Klienten eller en signeringskomponent skapar det kompletta objektet och dess issue-händelse. Tjänsten
lagrar aldrig utfärdarens eller innehavarens privata nycklar. Före registeranrop kontrolleras strikt
schema, hashar, historikregler, signaturer, nyckelroller, nät och policytider med `Vdo.Core` och
`Vdo.Crypto`. Objektets register måste exakt matcha den aktiva adaptern.

```text
Idempotency-Key: synthetic-issue-001
Content-Type: application/json
```

```json
{
  "object": {
    "format": "vdo-object-v1",
    "object_id": "11111111-1111-4111-8111-111111111111",
    "issuer": {"key_id":"vdo-key:SYNTHETIC","suite":"ed25519","public_key":"SYNTHETIC"},
    "owner": {"key_id":"vdo-key:SYNTHETIC-OWNER","suite":"ed25519","public_key":"SYNTHETIC"},
    "created_at": "2026-03-04T10:15:30.123Z",
    "claims": {"course":"DEMO-1","synthetic":true},
    "payload": null,
    "register": {"track":"memory","network":"synthetic-memory-local","protocol_version":"vdo-memory-register-v1"},
    "hash_algorithm": "sha-256",
    "issuer_signature": {"suite":"ed25519","key_id":"vdo-key:SYNTHETIC","value":"SYNTHETIC"}
  },
  "event": {
    "event_version": 1,
    "sequence": 0,
    "operation": "issue",
    "object_id": "11111111-1111-4111-8111-111111111111",
    "object_hash": "SYNTHETIC-HASH",
    "previous_hash": null,
    "actor": {"key_id":"vdo-key:SYNTHETIC","suite":"ed25519","public_key":"SYNTHETIC"},
    "recipient": {"key_id":"vdo-key:SYNTHETIC-OWNER","suite":"ed25519","public_key":"SYNTHETIC"},
    "occurred_at": "2026-03-04T10:15:31.123Z",
    "reason": null,
    "event_hash": "SYNTHETIC-EVENT-HASH",
    "signatures": [{"suite":"ed25519","key_id":"vdo-key:SYNTHETIC","value":"SYNTHETIC"}]
  }
}
```

Exempelvärdena är avsiktligt syntetiska platshållare; ett verkligt anrop måste ha kanoniska hashar och
riktiga signaturer. Svaret är registrets `CommitResult`:

```json
{
  "status": "final",
  "event_hash": "SYNTHETIC-EVENT-HASH",
  "sequence": 0,
  "receipt": {
    "track": "memory",
    "network": "synthetic-memory-local",
    "protocol_version": "vdo-memory-register-v1",
    "object_id": "11111111-1111-4111-8111-111111111111",
    "event_hash": "SYNTHETIC-EVENT-HASH",
    "sequence": 0,
    "role": "authoritative",
    "status": "final",
    "observed_at": "2026-03-04T10:15:32.123Z",
    "details": {"register_sequence":1,"test_only":true},
    "receipt_hash": "SYNTHETIC-RECEIPT-HASH",
    "receipt_signature": {"suite":"ed25519","key_id":"vdo-key:SYNTHETIC-REGISTER","value":"SYNTHETIC"}
  }
}
```

- `201`: skrivningen är `final`; `Location` pekar på objektets läsresurs.
- `202`: adaptern returnerade `pending` eller annan icke-final commitstatus; resultatet är inte slutligt.
- `422`: bland annat ogiltigt objekt, signatur, obetrodd nyckel eller fel registerbindning.
- `409`: bland annat `already_exists` eller `idempotency_conflict`.

## 5. Läs objekt, huvud och historik

### `GET /v1/objects/{id}`

Returnerar exakt det lagrade objektet och dess hash:

```json
{
  "object": {"format":"vdo-object-v1","object_id":"11111111-1111-4111-8111-111111111111"},
  "object_hash": "SYNTHETIC-HASH"
}
```

Exemplet är förkortat för läsbarhet; tjänstens verkliga `object` innehåller samtliga obligatoriska fält.
`200` returneras, `404 not_found` om objektet saknas och `400 invalid_object` för ett icke-kanoniskt ID.

### `GET /v1/objects/{id}/head`

```json
{
  "sequence": 1,
  "event_hash": "SYNTHETIC-WINNER-HASH",
  "state": "active",
  "owner": {"key_id":"vdo-key:SYNTHETIC-OWNER-B","suite":"ed25519","public_key":"SYNTHETIC"},
  "receipt_status": "final"
}
```

`200` returneras; `404 not_found` om objektet saknas. Huvudet kommer från registret och innehavaren ska
även kunna härledas genom historikuppspelning.

### `GET /v1/objects/{id}/history?after_sequence=-1&limit=100`

`after_sequence` är exklusiv och standardvärdet `-1` börjar före sekvens 0. `limit` är 1–1000, standard
100. Endast dessa två queryfält accepteras, högst en gång vardera och som kanoniska decimaltal utan plus,
blanksteg eller inledande nollor. `/v1/register`, objektläsning, huvudläsning och export accepterar inga
queryfält. Svaret innehåller stigande, luckfria poster:

```json
{
  "events": [{"event_version":1,"sequence":0,"operation":"issue","event_hash":"SYNTHETIC-EVENT-HASH"}],
  "next_after_sequence": 0,
  "has_more": true
}
```

Varje verklig händelse innehåller alla obligatoriska fält. När fler poster finns är
`next_after_sequence` den returnerade sista sekvensen. Vid slutet är värdet `null` och `has_more` är
`false`. `200` returneras; felaktiga sidgränser ger `400 invalid_event` och okänt objekt `404 not_found`.

## 6. Överlåta

### `POST /v1/objects/{id}/transfers`

```text
Idempotency-Key: synthetic-transfer-001
```

```json
{
  "event": {
    "event_version": 1,
    "sequence": 1,
    "operation": "transfer",
    "object_id": "11111111-1111-4111-8111-111111111111",
    "object_hash": "SYNTHETIC-HASH",
    "previous_hash": "SYNTHETIC-ISSUE-HASH",
    "actor": {"key_id":"vdo-key:SYNTHETIC-OWNER-A","suite":"ed25519","public_key":"SYNTHETIC"},
    "recipient": {"key_id":"vdo-key:SYNTHETIC-OWNER-B","suite":"ed25519","public_key":"SYNTHETIC"},
    "occurred_at": "2026-03-04T10:16:30.123Z",
    "reason": null,
    "event_hash": "SYNTHETIC-TRANSFER-HASH",
    "signatures": [{"suite":"ed25519","key_id":"vdo-key:SYNTHETIC-OWNER-A","value":"SYNTHETIC"}]
  },
  "expected_previous_hash": "SYNTHETIC-ISSUE-HASH"
}
```

Aktören ska vara aktuell innehavare. Mottagarens privata nyckel behövs inte för version 1. `201` och
`202` har samma betydelse som vid issue. Fel aktör ger `422 wrong_owner`; konkurrens ger
`409 conflicting_transfer`; återkallat objekt ger `409 revoked`. Ett lyckat svar är samma
`CommitResult`-form som vid issue, med ny sekvens och nytt kvitto.

## 7. Återkalla

### `POST /v1/objects/{id}/revocations`

Brödtexten har samma konvolut som transfer, men händelsen har `operation: "revoke"`, objektets utfärdare
som `actor`, `recipient: null` och en obligatorisk orsak:

```json
{
  "event": {
    "event_version": 1,
    "sequence": 2,
    "operation": "revoke",
    "object_id": "11111111-1111-4111-8111-111111111111",
    "object_hash": "SYNTHETIC-HASH",
    "previous_hash": "SYNTHETIC-TRANSFER-HASH",
    "actor": {"key_id":"vdo-key:SYNTHETIC-ISSUER","suite":"ed25519","public_key":"SYNTHETIC"},
    "recipient": null,
    "occurred_at": "2026-03-04T10:17:30.123Z",
    "reason": {"code":"demo_revoked","text":"Syntetisk återkallelse"},
    "event_hash": "SYNTHETIC-REVOKE-HASH",
    "signatures": [{"suite":"ed25519","key_id":"vdo-key:SYNTHETIC-ISSUER","value":"SYNTHETIC"}]
  },
  "expected_previous_hash": "SYNTHETIC-TRANSFER-HASH"
}
```

`201` innebär en terminal, final återkallelse. `202` är icke-finalt. Gammalt huvud ger
`409 stale_head`; upprepad revoke ger `409 revoked`. Objekt och historik raderas inte, och export är
fortfarande möjlig. Ett korrekt exporterat återkallat bevis har `head.state: "revoked"`.

## 8. Exportera signerat bevis

### `GET /v1/objects/{id}/proof`

Tjänsten läser objekt, hela historiken och huvudet. För minne och PostgreSQL hämtas huvudets auktoritativa
kvitto. När det aktiva registret är ScooterCoin hämtas i stället det redan lagrade auktoritativa kvittot för
varje exporterad händelse, i historikordning. Tjänsten spelar upp historiken, kontrollerar registerbindning,
finalitet, kvittosignaturer och händelselänkar, skapar nytt `proof_id` samt `exported_at`, signerar `proof_hash`
med den konfigurerade exportnyckeln och verifierar hela resultatet med P01/P02 före svar. Inga nya kvitton skapas
vid exporten och `vdo-proof-v1` återanvänder det befintliga `receipts`-fältet utan formatändring.

```json
{
  "format": "vdo-proof-v1",
  "proof_id": "22222222-2222-4222-8222-222222222222",
  "exported_at": "2026-03-04T10:20:30.123Z",
  "object": {"format":"vdo-object-v1","object_id":"11111111-1111-4111-8111-111111111111"},
  "history": [{"event_version":1,"sequence":0,"operation":"issue"}],
  "head": {"sequence":0,"event_hash":"SYNTHETIC-EVENT-HASH","state":"active","owner":{"key_id":"vdo-key:SYNTHETIC-OWNER"}},
  "receipts": [{"role":"authoritative","status":"final","event_hash":"SYNTHETIC-EVENT-HASH"}],
  "exporter": {"key_id":"vdo-key:SYNTHETIC-EXPORTER","suite":"ed25519","public_key":"SYNTHETIC"},
  "proof_hash": "SYNTHETIC-PROOF-HASH",
  "proof_signature": {"suite":"ed25519","key_id":"vdo-key:SYNTHETIC-EXPORTER","value":"SYNTHETIC"}
}
```

Även här är de inbäddade modellposterna förkortade i dokumentationen; verkliga svar är fullständiga.
`200` returneras endast när huvudets auktoritativa kvitto är `final`. `pending` eller `reorged` ger `409`:

```json
{
  "type": "about:blank",
  "title": "A final authoritative receipt is required.",
  "status": 409,
  "code": "not_final",
  "details": {"status":"pending"}
}
```

Ingen ofullständig eller osignerad bevisfil returneras. Minnes-, PostgreSQL- och ScooterCoin-simulatorbevis kan
kontrolleras med P06 även efter att tjänsten, simulatorn och det eventuella PostgreSQL-klustret stoppats. Resultatet
är då `VALID_AS_EXPORTED` om hela den exporterade historiken och kvittots profil är intakta.

För ScooterCoin verifierar P06 den råa transaktionen, txid, händelseåtagandet samt blockheader och Merkle-gren när
de finns. JSON-rapportens `anchor_checks` visar varje utförd kontroll och `not_present` för material eller länkar som
saknas. En ny tjänsteexport innehåller hela kvittokedjan, så `previous_output_link_valid` är `true` för varje transfer
efter issue. Ett äldre bevis med endast huvudkvittot verifieras fortfarande enligt samma v1-regler och visar
`not_present` för den länk som inte finns med. Om en komplett kedja saknar ett mellankvitto, har fel ordning, innehåller
en dubblett eller pekar på ett annat objekt avvisas beviset med `receipt_event_mismatch` i stället för ett delgodkännande.
Resultatet bevisar inte att blocket finns på aktuell bästa kedja eller att registret är aktuellt;
`current_best_chain_checked` och `current_register_state_checked` är `false`. Ett `anchor`-hashkvitto ersätter aldrig
det auktoritativa registret eller den klientvaliderade transferprofilen.

## 9. Problem details och statuskoder

Fel följer RFC 9457 med `application/problem+json`. Tillägget `code` innehåller den stabila
arkitektur-/registerkoden. `title` är ett generiskt, säkert meddelande. Endast godkända säkra
registerdetaljer, exempelvis aktuellt huvud eller kvittostatus, kan finnas i `details`. Stackspår,
interna undantagstexter, SQL, nyckelbytes, signaturbytes och brödtexter exponeras inte.

| Status | Exempel på betydelse och kod |
|---:|---|
| 200 | Läsning eller export lyckades. |
| 201 | Issue, transfer eller revoke är `final`. |
| 202 | Registret returnerade ett icke-finalt commitresultat. |
| 400 | Malformerad JSON, dubblettfält, överskriden JSON-gräns, fel konvoluttyp eller okänt konvolut-/queryfält, ogiltig idempotensheader, ID eller sidgräns; `invalid_object` eller `invalid_event`. |
| 401 | Utvecklarheader saknas eller är fel; `policy_denied`. |
| 403 | Registrets policy nekade åtgärden; `policy_denied`. |
| 404 | Objekt eller annan registerpost saknas; `not_found`. |
| 408 | Tjänstens tidsgräns överskreds; säkert generiskt `internal`. |
| 409 | `already_exists`, `revoked`, `stale_head`, `conflicting_transfer`, `idempotency_conflict` eller `not_final`. |
| 413 | JSON-brödtexten överstiger konfigurerad gräns; `invalid_object` eller `invalid_event`. |
| 415 | Medietyp eller charset är inte `application/json` med UTF-8; `unsupported_media_type`. |
| 422 | Modellfält, typer eller kanoniska värden samt signaturer och registerregler: `invalid_object`, `invalid_event`, `invalid_signature`, `wrong_owner`, `unsupported_version` eller `unsupported_algorithm`. |
| 500 | Oväntat internt fel; endast `internal`. |
| 503 | Registret är otillgängligt; `register_unavailable`. |

## Tolkningar

1. **Idempotens ligger i headern.** Registrets kommandon behåller `idempotency_key`, men HTTP-konvolutet
   innehåller endast `object`/`event` respektive `event`/`expected_previous_hash`. Det undviker två
   konkurrerande källor till samma nyckel.
2. **Klienten signerar affärshändelserna.** Tjänsten tar emot kompletta signerade objekt och händelser och
   innehar endast export- och registerrelaterade nycklar som behövs för dess egen adapter. Ingen ny
   nyckelhanteringsmodell för utfärdare eller innehavare har införts.
3. **Registerbindning är en indatavalidering.** Ett objekt vars track, nät eller protokoll inte exakt
   matchar den valda adaptern ger `422 invalid_object` före skrivning, inte ett tyst adapterbyte.
4. **Icke-final commit är inte 201.** `202` används när en adapter returnerar `pending` eller annan
   icke-final commitstatus. Export av icke-finalt huvud är alltid `409 not_final`.
5. **ScooterCoin-exporten innehåller hela kvittokedjan.** P07b hämtar de befintliga auktoritativa kvittona för alla
   exporterade händelser när ScooterCoin är aktivt register. Minne och PostgreSQL behåller huvudkvittot som enda
   kvitto. Det gemensamma registret har ingen lista över kompletterande ankare, så något sådant API har inte hittats på.
6. **Historiksidning använder null vid slut.** Det följer `HistoryPage.NextAfterSequence`. `has_more` är
   en HTTP-bekvämlighet härledd från samma värde och ändrar inte registerkontraktet.
7. **Utvecklarautentisering skyddar alla `/v1`-resurser.** `/health` är anonym. Schemat är uttryckligen
   syntetiskt och start stoppas i Production. Produktionsautentisering, tenants och behörigheter är öppna.
8. **Tidsgränsfel läcker inga interna detaljer.** Ett lokalt timeout-svar använder `408` med den säkra
   generella koden `internal`; ett avbrutet klientanrop får inget efterskrivet svar.
9. **Återkallade objekt kan exporteras.** Exportens finalitetsvillkor gäller kvittot, inte aktiv status.
   Offlineklienten avgör sedan den historiska garantin och visar `state: "revoked"`.
10. **Minne är endast lokal referens.** `memory` är standard för att tjänsten ska vara körbar utan
    extern miljö. PostgreSQL och ScooterCoin-simulatorn väljs uttryckligen, och `/v1/register` visar
    alltid den aktiva adapterns beständighets- och finalitetsgaranti.

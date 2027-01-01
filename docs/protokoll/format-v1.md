---
title: "Format v1: objekt, historik och bevis"
date: 2026-12-08
status: "Implementerad lokal profil för syntetiska prov"
---

# Format v1: objekt, historik och bevis

## 1. Avgränsning

Detta dokument beskriver implementationen i `Vdo.Core` av `vdo-object-v1`, historikposter med
`event_version: 1` och `vdo-proof-v1`. Formatnamn, domänseparatorer och algoritmidentifierare är
desamma som i `docs/arkitektur.md`.

P01 kontrollerar JSON, modellfält, hashar, ägarkedja och kvittoens struktur. P01 kontrollerar **inte**
kryptografiska signaturer eller tillit. Det ansvaret tillfaller P02. En lyckad
`ValidateStructureAndHashes` är därför inte ett fullständigt `VALID_AS_EXPORTED`.

## 2. JSON, kanonisering och primitive värden

### 2.1 Strikt inläsning

- Indata är exakt ett JSON-värde kodat som UTF-8 utan BOM. Efterföljande JSON-data, kommentarer och
  avslutande kommatecken avvisas. Vanligt JSON-blanksteg runt värdet tillåts.
- Dubblettnamn avvisas i alla objekt, även inne i `claims`, `details` och arrayer.
- Samtliga dokumenterade modellfält är obligatoriska. Det gäller även fält vars värde får vara `null`.
- Okända fält avvisas i varje versionsstyrd modellpost. `claims` och kvittoets `details` är däremot
  fria JSON-objekt; deras verksamhets- respektive adapterspecifika innehåll ägs inte av P01.
- Fältnamn och enumvärden är skiftlägeskänsliga. Ingen fältignorering eller versionsnedgradering sker.
- En JSON-fil får vara högst 16 MiB och ha högst 64 nivåer. Dessa gränser gäller både objekt och bevis.

### 2.2 JCS (`jcs-rfc8785`)

Hashindata kanoniseras med RFC 8785 och kodas som UTF-8 utan BOM:

- objektnamn sorteras lexikografiskt efter UTF-16-kodenheter,
- strängar behåller sina tecken utan Unicode-normalisering och använder JCS:s minimala JSON-escapes,
- JSON-tal tolkas som IEEE 754 binary64 och skrivs enligt ECMAScripts number-to-string-regler,
- `NaN`, oändligheter och tal utanför binary64-området avvisas,
- negativt noll kanoniseras som `0`.

`VdoJson.Serialize*` returnerar kanoniska bytes som standard. Indragning och ursprunglig
nyckelordning påverkar därför varken kanoniska bytes eller hashar. `indented: true` kan användas för
läsbar JSON; samma logiska modell ger samma hash när den läses in igen.

### 2.3 Heltal, UUID, tid och base64url

Protokollfälten `event_version`, `sequence` och `size_bytes` skrivs som JSON-heltal utan decimal eller
exponent. De måste vara icke-negativa och högst `9007199254740991` (`2^53-1`). Samma gräns används för
sekvens i huvud och kvitto. Tal inne i fria `claims` och `details` följer i stället JCS:s binary64-regler.

`object_id` och `proof_id` är gemena, kanoniska UUID i 36-teckensform. Nil-UUID avvisas. Nya värden ska
skapas med kryptografiskt säker slump av den komponent som skapar objektet eller exporten.

Tidpunkter har exakt 24 tecken: `yyyy-MM-ddTHH:mm:ss.fffZ`, till exempel
`2026-12-08T10:15:30.123Z`. Offsetform, annan tidszon, annat antal millisekundsiffror och gemet `z`
avvisas. Händelsetider behöver inte vara kronologiskt sorterade; sekvens och hashkedja är auktoritativa.

Hashar, publika nycklar och signaturer är base64url utan padding. Indata måste vara den kanoniska
kodningen, inklusive korrekta slutbitar. En `sha-256`-hash är exakt 32 råa byte. Publika nycklar och
signaturvärden får inte vara tomma. Algoritmspecifika längder och kodningar kontrolleras av P02.

## 3. Algoritmer och nyckelreferenser

Version 1 använder `sha-256` och `jcs-rfc8785`. Signaturposter och nyckelreferenser tillåter identifierarna
`ed25519` och `ecdsa-secp256r1-sha256`. Andra algoritmer ger `unsupported_algorithm`.

En nyckelreferens har exakt fälten:

```json
{
  "key_id": "vdo-key:...",
  "suite": "ed25519",
  "public_key": "..."
}
```

`key_id` är `vdo-key:` följt av base64url för SHA-256 av de råa publika nyckelbytena. P01 kontrollerar
denna bindning men skapar ingen tillit till nyckeln.

En signaturpost har exakt `{suite, key_id, value}`. Objektets signatur måste peka på `issuer`, bevisets
på `exporter`, och minst en händelsesignatur måste peka på händelsens `actor`. Detta är strukturella
kontroller; den matematiska signaturen och tillitsarkivet kontrolleras först av P02.

## 4. `vdo-object-v1`

| Fält | Exakt regel |
|---|---|
| `format` | Strängen `vdo-object-v1`. |
| `object_id` | Gemet, icke-nil UUID. |
| `issuer` | Nyckelreferens för utfärdaren. |
| `owner` | Nyckelreferens för första innehavaren. |
| `created_at` | Tidformatet i avsnitt 2.3. |
| `claims` | JSON-objekt. Verksamhetsschemat ligger utanför P01. |
| `payload` | `null` eller exakt `{media_type, digest, size_bytes}`. |
| `register` | Exakt `{track, network, protocol_version}`. |
| `hash_algorithm` | `sha-256`. |
| `issuer_signature` | Signaturpost bunden till `issuer`. |

`digest` har exakt `{algorithm, value}` med `algorithm: "sha-256"` och en 32-byte-hash. `media_type` får
inte vara tom. Externa dokumentbytes ingår aldrig i objektet och normaliseras inte; `size_bytes` anger
dess byteantal och `digest.value` hash av exakt dessa bytes.

Tillåtna registerkombinationer är:

| `track` | `protocol_version` | `network` |
|---|---|---|
| `memory` | `vdo-memory-register-v1` | Icke-tomt syntetiskt test-ID. |
| `postgresql` | `vdo-sql-register-v1` | Gemet installations-UUID. |
| `fabric` | `vdo-fabric-chaincode-v1` | Icke-tom kanal-/genesisbindning. |
| `scootercoin` | `vdo-scootercoin-anchor-v1` eller `vdo-scootercoin-transfer-v1` | Icke-tom kedjeidentifierare. |

P01 kontrollerar nätsträngens närvaro och SQL-formen, men tolkar inte Fabric- eller
ScooterCoin-identifierarens interna format.

Objektets hash och signaturpreimage är:

```text
object_hash = SHA256(ASCII("vdo-object-v1\0") || JCS(objekt utan issuer_signature))
object_signature_preimage = ASCII("vdo-object-signature-v1\0") || object_hash
```

## 5. Historikpost med `event_version: 1`

| Fält | Exakt regel |
|---|---|
| `event_version` | Heltalet `1`. |
| `sequence` | `0` för issue, därefter exakt ett steg per post. |
| `operation` | `issue`, `transfer` eller `revoke`. |
| `object_id` | Samma som inbäddat objekt. |
| `object_hash` | Samma beräknade objekt-hash i alla poster. |
| `previous_hash` | `null` i post 0, annars föregående `event_hash`. |
| `actor` | Utfärdare vid issue/revoke; aktuell innehavare vid transfer. |
| `recipient` | Första/nya innehavaren vid issue/transfer; `null` vid revoke. |
| `occurred_at` | Deklarerad händelsetid i formatet i avsnitt 2.3. |
| `reason` | `null` eller exakt `{code, text}`. |
| `event_hash` | Base64url för hashbindningen nedan. |
| `signatures` | 1–16 signaturposter, varav minst en är bunden till `actor`. |

`reason.code` är en icke-tom maskinläsbar sträng. `reason.text` är ett obligatoriskt fält som får vara
`null` eller en sträng på högst 1024 UTF-16-kodenheter. Revoke kräver en orsakspost med kod. Andra
operationer får ha en orsakspost men kräver ingen.

```text
event_hash = SHA256(ASCII("vdo-event-v1\0") || JCS(post utan event_hash och signatures))
event_signature_preimage = ASCII("vdo-event-signature-v1\0") || event_hash
```

Uppspelning börjar med objektets `owner` och tillståndet `active`. Issue måste vara post 0 och ha objektets
utfärdare och första innehavare. Transfer flyttar innehavaren till `recipient`. Revoke behåller senaste
innehavaren men ändrar tillståndet till `revoked` och är terminalt. Sekvensgap, fel föregångare, fel aktör,
extra issue eller händelse efter revoke ger `invalid_event` och inget godkänt huvud.

## 6. Registerkvitto

Ett kvitto har exakt fälten `track`, `network`, `protocol_version`, `object_id`, `event_hash`, `sequence`,
`role`, `status`, `observed_at`, `details`, `receipt_hash` och `receipt_signature`.

- `role` är `authoritative` eller `anchor`.
- `status` är `pending`, `final` eller `reorged`.
- `details` är ett JSON-objekt vars adapterspecifika schema styrs av `protocol_version`.
- Kvittot måste peka på samma objekt och på exakt den händelse som har både angiven `sequence` och
  `event_hash`.
- Ett auktoritativt kvitto måste ha samma register- och protokollbindning som objektet. Ett kompletterande
  ankare får tillhöra ett annat register.

```text
receipt_hash = SHA256(ASCII("vdo-receipt-v1\0") || JCS(kvittot utan receipt_hash och receipt_signature))
receipt_signature_preimage = ASCII("vdo-receipt-signature-v1\0") || receipt_hash
```

P01 kontrollerar kvittohash och struktur men inte registersignatur, Merkle-gren, Fabric-attester eller
adapterbevis.

## 7. `vdo-proof-v1`

| Fält | Exakt regel |
|---|---|
| `format` | Strängen `vdo-proof-v1`. |
| `proof_id` | Nytt gemet, icke-nil UUID. |
| `exported_at` | Exporttid i formatet i avsnitt 2.3. |
| `object` | Komplett `vdo-object-v1`. |
| `history` | 1–10000 luckfria poster från sekvens 0. |
| `head` | Exakt `{sequence, event_hash, state, owner}`. |
| `receipts` | 1–256 kvitton enligt avsnitt 6. |
| `exporter` | Nyckelreferens för exportören. |
| `proof_hash` | Base64url för hashbindningen nedan. |
| `proof_signature` | Signaturpost bunden till `exporter`. |

`head.state` är `active` eller `revoked`. Hela huvudet måste vara exakt det resultat som uppspelning av
`history` ger; ett separat deklarerat ägarvärde får aldrig åsidosätta historiken.

Minst ett kvitto måste ha `role: "authoritative"`, `status: "final"` och peka på exporthuvudet. Om det
saknas ges `not_final`. Bevisvalideringen kontrollerar därefter samtliga kvittohashar och slutligen
`proof_hash`.

```text
proof_hash = SHA256(ASCII("vdo-proof-v1\0") || JCS(beviset utan proof_hash och proof_signature))
proof_signature_preimage = ASCII("vdo-proof-signature-v1\0") || proof_hash
```

## 8. Stabila felkoder i P01

| Kod | Användning |
|---|---|
| `invalid_object` | Objekt-, bevis-, huvud- eller kvittoschema; ogiltigt primitivt värde; fel objekt-, kvitto- eller bevishash; kvitto som inte matchar historik/register. |
| `invalid_event` | Händelseschema, händelsehash, sekvens, föregångare, aktör, ägarkedja eller deklarerat huvud som inte matchar uppspelning. |
| `unsupported_version` | Annat objekt-/bevisformat, `event_version` eller registerprotokoll. |
| `unsupported_algorithm` | Annan hash-, kanoniserings- eller signaturalgoritm än den uttryckligen tillåtna profilen. |
| `not_final` | Slutligt auktoritativt kvitto för exporthuvudet saknas. |

`VdoFormatException.ErrorCode` innehåller koden. Inget nytt `invalid_proof` har införts. P02 använder
`invalid_signature` för kryptografiskt felaktiga eller obetrodda signaturer enligt sitt eget kontrakt.

## 9. Guldvektorer

`test-vectors/vdo-object-v1` innehåller `minimal` och `payload`.
`test-vectors/vdo-proof-v1` innehåller `revoked` med sekvens 0, 1 och 2. För varje vektor finns:

- `.json`: fullständig indata med indragning,
- `.canonical.hex`: JCS-bytes för hela indatan som hex,
- `.unsigned.canonical.hex`: JCS-bytes för respektive hashindata som hex,
- `.object_hash` eller `.proof_hash`: förväntad base64url-hash.

Alla filer är UTF-8 utan BOM och LF. Testerna läser filerna från disk och räknar dessutom hasharna med
domänseparator plus `unsigned.canonical.hex`. Signaturvärdena i P01-vektorerna är syntetiska
formatplaceholders, inte påstådda giltiga Ed25519-signaturer. P02 ska lägga till riktiga kryptografiska
vektorer utan att ändra P01:s hashindata.

## 10. Publik API-gräns för P02

- `VdoJson`: strikta `DeserializeObject/Event/Receipt/Proof` och deterministiska `Serialize*`.
  `DeserializeProof` kontrollerar struktur; användaren måste även anropa
  `VdoProofValidator.ValidateStructureAndHashes` för hashar, historik, huvud och kvitton.
- `HashBindings`: `ComputeObjectHash`, `ComputeEventHash`, `ComputeReceiptHash`, `ComputeProofHash`, samt
  `ObjectSignaturePreimage`, `EventSignaturePreimage`, `ReceiptSignaturePreimage` och
  `ProofSignaturePreimage`.
- `VdoHistory.Replay`: härleder huvudet utan att verifiera signaturer.
- `VdoProofValidator.ValidateStructureAndHashes`: kombinerar struktur, hashar, historik och kvitton men
  gör inget kryptografiskt eller tillitsbaserat godkännande.
- `VdoKeyIds.FromPublicKey`, `Base64Url`, `VdoTime`, `VdoConstants` och `VdoErrorCodes` är gemensamma
  hjälpare. Modellerna är publika records och kan kompletteras med beräknade hashar genom `with`-uttryck.

## Tolkningar

Följande val görs där arkitekturen inte anger varje detalj. De ändrar inga etablerade fältnamn,
operationsnamn, algoritmidentifierare eller felkoder.

1. **Obligatoriska nullfält:** `payload`, `previous_hash`, `recipient`, `reason` och `reason.text` måste
   finnas även när värdet är `null`. Det förhindrar att ett borttaget fält tolkas som ett avsiktligt null.
2. **Orsakens form:** `reason` tolkas som `{code, text}`; koden är obligatorisk och fritexten kan vara null.
3. **Fria objekt:** endast `claims` och `details` är öppna för verksamhets-/adapterfält. Alla andra objekt
   är slutna. Dubbletter är förbjudna även i de fria objekten.
4. **Heltal:** protokollheltal måste använda heltalstoken utan exponent och ligga inom JavaScripts säkra
   heltalsområde. Nil-UUID avvisas eftersom den inte kan vara ett nytt slumpmässigt objekt-/bevis-ID.
5. **Felklass för bevis:** eftersom arkitekturen inte definierar `invalid_proof` används `invalid_object`
   för bevis-/kvittostruktur och `invalid_event` för historik-/huvudfel. Inga nya felkoder har skapats.
6. **Storleksgränser:** D09:s lokala profil konkretiseras till 16 MiB JSON, djup 64, 10000 händelser,
   256 kvitton, 16 händelsesignaturer och 1024 UTF-16-kodenheter i orsakstext. Dessa är formatgränser,
   inte registerkvoter.
7. **Registerprotokoll:** endast de namngivna v1-protokollen accepteras för respektive track. PostgreSQL:s
   installations-ID tolkas som kanoniskt gemet UUID. Fabric- och ScooterCoin-nät tolkas inte djupare i P01.
8. **Ankarkvitton:** auktoritativa kvitton måste matcha objektets register; ankare får ha annan
   registerbindning men räknas aldrig som det obligatoriska slutkvittot.
9. **Huvud vid revoke:** innehavaren ändras inte av revoke, medan tillståndet blir `revoked`. Alla
   efterföljande poster avvisas.
10. **Tidsordning:** deklarerade tider behöver inte vara monotona eftersom arkitekturen bara kräver deras
    format och skiljer dem från registerobservationer. Sekvens och hashar avgör historikens ordning.
11. **Nyckel- och signaturlängder:** P01 kräver kanonisk base64url och icke-tomma värden men låser inte
    algoritmspecifika längder. Det är en del av P02:s kryptografiska profil.
12. **Signatur- och tillitsgräns:** P01 godkänner endast struktur och hashbindningar. Signaturbytes i
    guldvektorerna är medvetet syntetiska placeholders och utgör inget kryptografiskt acceptansresultat.

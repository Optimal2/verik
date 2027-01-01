---
title: "Nycklar, signaturer och tillitsarkiv v1"
date: 2026-12-08
status: "Implementerad lokal profil för syntetiska prov"
---

# Nycklar, signaturer och tillitsarkiv v1

## 1. Avgränsning

`Vdo.Crypto` implementerar P02 ovanpå `Vdo.Core` utan att ändra P01:s modeller, hashar eller
preimages. Biblioteket verifierar matematiska signaturer och lokal tillit, men kontrollerar inte
registeradapternas Merkle-, block- eller attesteringsbevis. Det gör inga nätverksanrop och innehåller
ingen nyckelgenerering eller permanent privat nyckellagring.

Privata nycklar förekommer endast i tester och uttryckligen märkta syntetiska testvektorer. En inbäddad
publik nyckel identifierar en signerare men skapar aldrig tillit i sig.

## 2. Signaturprofiler och kodning

Registret `VdoSignatureSuiteRegistry` är nycklat på det exakta, skiftlägeskänsliga suite-ID:t.
Standardregistret innehåller:

| Suite | Publik nyckel | Privat testnyckel | Signatur | Beräkning |
|---|---|---|---|---|
| `ed25519` | 32 råa byte | 32-byte seed | 64 råa byte | Ed25519 över hela P01-preimagen |
| `ecdsa-secp256r1-sha256` | 65 byte, okomprimerad X9.62 `04 \|\| X \|\| Y` | 32-byte skalär D | 64 byte IEEE P1363 `r \|\| s` | ECDSA P-256 med SHA-256 över hela P01-preimagen |

P-256-signaturer måste ha icke-noll `r` och `s` samt **low-S**, det vill säga `s <= n/2`. Signeraren
normaliserar ett eventuellt high-S-resultat till low-S. DER, high-S, extra nollbyte, trunkering och andra
kodningar avvisas. Detta ger exakt en accepterad signaturkodning och undviker vanlig ECDSA-malleability.

`key_id` är alltid `vdo-key:` följt av base64url utan padding för SHA-256 av de råa publika
nyckelbytena. Verifieraren kontrollerar både den bindningen och att signaturpostens `key_id` och `suite`
exakt matchar nyckelreferensen. En publik nyckel eller signatur med fel längd ger `invalid_signature`.
Okänd svit eller försök att byta svit mellan nyckel och signatur ger `unsupported_algorithm`.

## 3. Domänseparation och publik signerings-API

P01:s funktioner används oförändrade:

```text
ASCII("vdo-object-signature-v1\0")  || object_hash
ASCII("vdo-event-signature-v1\0")   || event_hash
ASCII("vdo-receipt-signature-v1\0") || receipt_hash
ASCII("vdo-proof-signature-v1\0")   || proof_hash
```

`VdoSigner` exponerar:

- `SignObject`, `SignEvent`, `SignReceipt` och `SignProof` för P01-modeller,
- `SignObjectHash`, `SignEventHash`, `SignReceiptHash` och `SignProofHash` för redan beräknade hashar,
- `SignPreimage` för en redan konstruerad P01-preimage.

`SignReceipt` tar registrets nyckelreferens separat eftersom P01:s kvitto innehåller en signaturpost men
ingen inbäddad registernyckel. Samma upplösning från tillitsarkivet används vid verifiering.

En signatur över samma 32-byte-hash men med fel domänseparator är ogiltig. Biblioteket gissar aldrig en
annan domän eller svit efter ett misslyckande.

## 4. Verifieringsresultat

Alla verifieringsmetoder returnerar `VdoVerificationResult`. `IsValid` är sant endast när samtliga
efterfrågade kontroller har lyckats. Vid fel finns ett stabilt `ErrorCode` och ett diagnostiskt `Message`.
Ett misslyckat resultat har aldrig ett godkänt `Head` eller en godkänd arkivversion.

### 4.1 Matematisk verifiering

`VdoVerifier` kontrollerar nyckelbindning, längder, kanonisk kodning och matematisk signatur utan att ge
tillit. Dess modell- och hashmetoder speglar signerings-API:t. `VerifyEvent` kräver exakt en entydig
aktörssignatur för direktverifiering.

### 4.2 Tillitsbaserad verifiering

`VdoTrustedVerifier` kombinerar matematik med roll, nät och policytid. `VdoProofCrypto.Verify` är den
fullständiga P02-gränsen för P03/P06 och utför i ordning:

1. P01:s `ValidateStructureAndHashes`, inklusive historik, huvud, kvitton och slutkvitto.
2. Objektsignaturen med rollen `issuer` vid `created_at`.
3. Varje händelsesignatur. Aktören har rollen `issuer` vid issue/revoke och `owner` vid transfer,
   med policytid `occurred_at`.
4. Varje kvittosignatur med rollen `register`, kvittots nät och `observed_at`.
5. Bevissignaturen med rollen `exporter`, objektets registernät och `exported_at`.

Extra händelsesignaturer ignoreras inte. Deras nyckel måste lösas i arkivet och signaturen måste verifiera;
aktörs- och mottagarnycklar i P01 används inte som en outtalad global nyckeldatabas. Först efter alla steg
returneras det uppspelade huvudet tillsammans med använd arkivversion och policytid.

P01:s strukturfel behåller sina felkoder. En ändring som bryter en P01-hash kan alltså ge `invalid_event`
eller `invalid_object` före signatursteget. När en ändrad modellposts hash räknas om och den gamla
signaturen prövas kryptografiskt är resultatet `invalid_signature`.

## 5. Versionerat tillitsarkiv

### 5.1 JSON-format

`VdoTrustArchiveJson` läser och skriver `vdo-trust-archive-v1`. JSON är UTF-8 utan BOM, högst 1 MiB och
högst 32 nivåer. Fält är obligatoriska, dubbletter och okända fält avvisas. `valid_to` och `successor`
måste finnas även när de är null. Serialiserad indentering använder LF även på Windows.

Exempel med endast publika syntetiska uppgifter:

```json
{
  "format": "vdo-trust-archive-v1",
  "version": 3,
  "keys": [
    {
      "key_id": "vdo-key:...",
      "suite": "ed25519",
      "public_key": "...",
      "role": "issuer",
      "network": "synthetic-memory-network",
      "valid_from": "2020-01-01T00:00:00.000Z",
      "valid_to": "2027-01-01T00:00:00.000Z",
      "successor": "vdo-key:..."
    }
  ]
}
```

Roll är exakt `issuer`, `owner`, `register` eller `exporter`. Tidsformatet är P01:s UTC-format med exakt
millisekunder. Nät måste matcha exakt. Strängen `*` är en uttrycklig nätwildcard för issuer/owner/exporter,
men tillåts inte för registerkvitton. Registernycklar binds alltid till det exakta nät-ID:t.

### 5.2 Giltighet och efterträdare

Giltighetsintervallet är halvöppet: `[valid_from, valid_to)`. Nyckeln är alltså ogiltig exakt vid
`valid_to`. `valid_to: null` saknar övre gräns. Historisk verifiering använder händelsens deklarerade tid,
inte verifieringsdatorns klocka. Detta följer arkitekturens D06 men bevisar inte att den deklarerade tiden
är en oberoende tidsstämpel.

Om `successor` anges måste efterträdaren finnas i samma arkiv, ha annan `key_id`, samma roll och nät samt
`valid_from` exakt lika med företrädarens `valid_to`. Cykler och saknade eller icke sammanhängande
efterträdare avvisas. Gamla och nya nycklar finns samtidigt kvar så att gamla händelser kan verifieras vid
sin egen policytid. En efterträdare ger inte rätt att använda den gamla nyckeln efter dess sluttid.

### 5.3 Skydd mot återställning

`VdoTrustArchiveStore.Replace` accepterar endast version `aktuell + 1`. Samma eller lägre version avvisas
som rollback/replay med `unsupported_version`; ett hopp avvisas som `invalid_object`. Ersättningen är
trådsäker och sker först efter att kandidaten har validerats.

Lagringen är den lokala monotonicitetsgränsen. P06 eller driftkomponenten måste bevara senast accepterade
version över omstarter och använda samma kontroll vid import. Distributionssignatur, root-byte och
signerat rotationskvitto är inte inbyggda i detta arkivformat; de kräver det separata styrningsbeslut som
arkitekturens D03 anger.

## 6. Felkoder och beroenden

P02 inför inga nya felkoder:

| Kod | Användning |
|---|---|
| `invalid_signature` | Matematiskt fel, fel nyckelbindning/längd/kodning, obetrodd nyckel, fel roll/nät eller nyckel utanför policytiden. |
| `unsupported_algorithm` | Okänd svit eller svitbyte mellan nyckelreferens och signatur. |
| `invalid_object` | Ogiltigt arkivschema eller ogiltig versionssekvens; även P01:s objekt-/kvittofel. |
| `unsupported_version` | Nytt arkivformat eller arkivrollback/replay; även P01:s formatversionsfel. |
| P01:s övriga koder | Bevisets struktur, historik och finalitet behåller P01:s betydelse. |

Den installerade .NET 10.0.404-profilen erbjuder inget publikt Ed25519-API på Windows. Därför används
**BouncyCastle.Cryptography 2.6.2**, exakt pinnad i `Directory.Packages.props`, under **MIT-licensen**.
Ed25519 är isolerad i `Ed25519SignatureSuite` bakom `IVdoSignatureSuite`. P-256 använder endast BCL:s
`System.Security.Cryptography.ECDsa`. Ingen egen kurvaritmetik finns i implementationen.

## 7. Testvektorer och API för P03/P06

`test-vectors/crypto/` innehåller:

- `rfc8032-ed25519.json`: RFC 8032 avsnitt 7.1, TEST 1–3, för att oberoende låsa primitivens beteende.
- `domain-preimages.json`: båda sviterna över objekt-, händelse-, kvitto- och bevis-preimages med
  deterministiska syntetiska testnycklar.
- `trust-archive-v1.json`: publik versions- och efterträdarvektor.

RFC-nycklarna är publicerade standardtestnycklar och de övriga nycklarna är deterministiskt härledda enbart
för prov. Samtliga privata värden är märkta `SYNTHETIC-TEST-ONLY`; de är aldrig drift- eller kundnycklar.

P03/P06 ska i första hand anropa:

```csharp
var signature = new VdoSigner().SignEvent(eventWithHash, privateKey);
var mathematical = new VdoVerifier().VerifyEvent(eventValue);
var trusted = new VdoTrustedVerifier().VerifyObject(objectValue, archive);
var complete = VdoProofCrypto.Verify(proof, archive);
var loaded = VdoTrustArchiveJson.Deserialize(trustBytes);
```

`complete.IsValid` är P02:s enda fullständiga kryptografiska godkännande. P06 måste dessutom tillämpa
adapterbevis och användarpolicy innan texten `VALID_AS_EXPORTED` visas.

## Tolkningar

1. **P-256-kodning:** rå X9.62 för publik nyckel och fast 64-byte P1363 low-S för signatur är den enda
   accepterade profilen. DER och high-S avvisas uttryckligen.
2. **Privata testformat:** Ed25519 använder 32-byte seed och P-256 en 32-byte skalär. PKCS#8, PEM, HSM och
   permanent privat nyckellagring lämnas till senare integrationspaket.
3. **Policytider:** objekt, händelse, kvitto och bevis använder respektive deklarerad tidpunkt. Arkivets
   intervall är halvöppet så att en efterträdare kan börja exakt när företrädaren slutar.
4. **Roller vid historik:** issue/revoke kräver issuer-tillit och transfer owner-tillit för aktören. Detta
   hindrar en betrodd utfärda nyckel från att automatiskt bli betrodd innehavarnyckel.
5. **Efterträdare:** kedjan måste vara inbäddad, acyklisk och tidsmässigt sammanhängande i samma arkiv.
   Algoritmbyte är tillåtet om roll, nät och tidsgräns uppfylls.
6. **Extra signaturer:** de måste lösas och verifieras i stället för att ignoreras. Direkt händelse-API:t
   kräver en entydig aktörssignatur; den fulla bevisverifieraren kontrollerar dessutom övriga poster.
7. **Obetrodda signaturer:** arkitekturen har ingen separat `untrusted_key`-kod. Matematiskt giltiga men
   obetrodda eller policynekade nycklar använder därför `invalid_signature` och ett meddelande som anger
   orsaken, utan något delgodkännande.
8. **Svitbyte:** en konflikt mellan nyckelreferensens och signaturpostens svit behandlas som
   `unsupported_algorithm`, inte som en anledning att prova båda sviterna.
9. **Rollbackgräns:** den medföljande lagringen skyddar en aktiv lokal uppgraderingskedja. Beständig
   rollback-detektion över omstarter kräver att anroparen bevarar senaste accepterade arkivversion.
10. **Arkivdistribution:** arkivet är versionsstyrt men inte ett nytt signerat rotationsprotokoll. Root-
    distribution och signerade rotationskvitton lämnas till D03-styrning i stället för att härledas tyst.

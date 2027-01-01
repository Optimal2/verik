---
title: "Registerkontrakt och delad konformanssvit"
date: 2026-12-08
status: "Implementerad lokal profil för syntetiska prov"
---

# Registerkontrakt och delad konformanssvit

## 1. Avgränsning

`Vdo.Register.Abstractions` fryser det gemensamma C#-kontraktet för arkitekturens åtta operationer:
`Issue`, `Transfer`, `Revoke`, `GetObject`, `GetHistory`, `GetHead`, `GetReceipt` och `Replay`.
`Vdo.Register.Memory` är referensadaptern för spåret `memory` med protokollet
`vdo-memory-register-v1`. Den används endast för lokala, syntetiska tester och ger ingen beständighet.

Kontraktet använder P01:s publika modeller utan att ändra dem. Signaturgränserna är injicerbara så att
P02:s riktiga kryptografi kan användas utan någon ändring av registerkontraktet. Konformanssviten använder
under tiden deterministiska, syntetiska signaturbytes. Dessa är inte Ed25519-kryptografi trots att P01:s
profilidentifierare `ed25519` används i testmodellerna.

## 2. Publik C#-API

Samtliga registeranrop returnerar `Task`, behåller arkitekturens operationsnamn och tar ett valfritt
`CancellationToken` sist:

```csharp
public interface IRegister
{
    Task<CommitResult> Issue(IssueCommand command, CancellationToken cancellationToken = default);
    Task<CommitResult> Transfer(TransferCommand command, CancellationToken cancellationToken = default);
    Task<CommitResult> Revoke(RevokeCommand command, CancellationToken cancellationToken = default);
    Task<ObjectRecord> GetObject(Guid objectId, CancellationToken cancellationToken = default);
    Task<HistoryPage> GetHistory(
        Guid objectId, long afterSequence, int limit, CancellationToken cancellationToken = default);
    Task<HeadRecord> GetHead(Guid objectId, CancellationToken cancellationToken = default);
    Task<VdoReceipt> GetReceipt(
        Guid objectId, string eventHash, CancellationToken cancellationToken = default);
    Task<ReplayPage> Replay(
        string? afterCursor, int limit, CancellationToken cancellationToken = default);
}
```

Kommandona är:

- `IssueCommand(Object, Event, IdempotencyKey)` med signerat objekt och signerad issue-händelse.
- `TransferCommand(Event, ExpectedPreviousHash, IdempotencyKey)`.
- `RevokeCommand(Event, ExpectedPreviousHash, IdempotencyKey)`.

Svarsmodellerna är:

- `CommitResult(Status, EventHash, Sequence, Receipt)`.
- `ObjectRecord(Object, ObjectHash)`.
- `HeadRecord(Sequence, EventHash, State, Owner, ReceiptStatus)`.
- `HistoryPage(Events, NextAfterSequence)`.
- `ReplayEntry(Cursor, Object, Event)` och `ReplayPage(Entries, NextCursor)`.

`FinalityStatus` innehåller exakt `pending`, `final` och `reorged`. `ObjectState` innehåller exakt
`active` och `revoked`. En adapter returnerar `final` först när dess spårs finalitetsvillkor är uppfyllt.
Ett `pending`-resultat är inte ett slutligt lyckat skrivresultat.

## 3. Idempotens och kanonisk begäran

`RegisterRequestHash.Compute` beräknar `request_hash` som base64url utan padding för SHA-256 över JCS för
hela den logiska begäran. Mappningen använder fälten:

- Issue: `operation`, `object`, `event`, `idempotency_key`.
- Transfer och Revoke: `operation`, `event`, `expected_previous_hash`, `idempotency_key`.

`operation` är respektive `issue`, `transfer` eller `revoke`. Objekt och händelse bäddas in med P01:s
kanoniska JSON. Ingen ytterligare domänseparator läggs till runt request-hashen.

Idempotensnyckeln är adapterglobal, inte begränsad till ett objekt. Samma nyckel och samma hash returnerar
ursprungliga committade resultatet utan ny händelse. Samma nyckel med annan hash ger
`idempotency_conflict`. Detta gäller även ett exakt revoke-återförsök efter att objektet blivit terminalt.
En nyckel får vara 1–256 tecken och får inte vara blank.

## 4. Vad varje adapter måste garantera

1. **Självständig validering:** Kontrollera P01-struktur, objekt-/händelsehash, obligatorisk aktörssignatur,
   registerbindning, operation, sekvens och föregångare vid varje skrivning, även om tjänsten redan gjort det.
2. **Atomisk Issue:** Objekt, händelse noll, huvud, idempotensresultat och kvitto skapas atomiskt. Samma objekt
   eller händelse utan matchande idempotens ger `already_exists`.
3. **Huvudjämförelse:** Transfer och Revoke kontrollerar `expected_previous_hash` mot det låsta aktuella
   huvudet. En förlorande Transfer ger `conflicting_transfer`; ett gammalt huvud för Revoke ger `stale_head`.
4. **Ägare och återkallelse:** Transfer kräver aktuell innehavare, annars `wrong_owner`. Revoke kräver
   utfärdaren och orsakskod. Efter revoke ger alla nya skrivningar `revoked`; historiken finns kvar.
5. **Konkurrens:** Två olika transfers från samma huvud får aldrig båda appendas. Exakt en kan bli auktoritativ
   vinnare och den andra ger `conflicting_transfer`. Händelsesekvenser får inte dupliceras.
6. **Läsgarantier:** `GetObject` returnerar samma kanoniska objekt. `GetHistory` är stigande och luckfri.
   `GetHead` visar endast det auktoritativa huvudet. `GetReceipt` returnerar exakt matchande objekt och hash.
7. **Stabil replay:** `Replay` har en stabil global registerordning över alla objekt. Samma avslutade intervall
   kan läsas två gånger med identiska händelsehashar och markörer, utan bortfall eller dubbletter.
8. **Säkra fel:** Mappa interna fel till `RegisterErrorCodes` utan SQL-text, peer-svar, stackspår eller
   hemligheter. Oväntade fel blir `internal` med det generiska publika meddelandet.
9. **Ingen osynlig historik:** Det finns inga `Update`- eller `Delete`-operationer i kontraktet.

`afterSequence` är exklusiv: `-1` börjar före sekvens 0. `limit` är 1–1000 för både historik och replay.
`NextAfterSequence` respektive `NextCursor` är `null` när sidan avslutar det tillgängliga intervallet.
En replaymarkör är opak för klienten och ska endast tolkas av den adapter som skapade den.

## 5. Signering och mappning till Vdo.Crypto

Kontraktet innehåller två små gränssnitt:

```csharp
public interface ISignatureVerifier
{
    bool Verify(KeyReference key, Signature signature, ReadOnlySpan<byte> preimage);
}

public interface IReceiptSigner
{
    string Suite { get; }
    string KeyId { get; }
    Signature Sign(ReadOnlySpan<byte> preimage);
}
```

`preimage` är exakt P01:s bytes från `HashBindings.ObjectSignaturePreimage`,
`EventSignaturePreimage`, `ReceiptSignaturePreimage` eller `ProofSignaturePreimage`. Registret använder de tre
första vid validering respektive kvittosignering. `KeyReference` binder `key_id`, `suite` och rå publik nyckel.

Vdo.Crypto kan implementera gränssnitten direkt:

- `ISignatureVerifier.Verify` avkodar P01-nyckeln, kontrollerar `suite`/`key_id` och verifierar de riktiga
  algoritmbytesen över den mottagna preimagen. En okänd algoritm mappas till `unsupported_algorithm`; en
  matematiskt felaktig eller felbunden signatur blir `invalid_signature`.
- `IReceiptSigner` representerar registrets privata signeringsnyckel. `Suite` och `KeyId` beskriver den publika
  registeridentiteten och `Sign` returnerar en P01-`Signature`. Den privata nyckeln lämnar inte komponenten.
- Samma kryptokomponents objekt- och händelsesignering används av klient-/tjänstefixturer, men behöver inte
  utöka registergränssnittet. Beroenderiktningen kan därför vara Vdo.Crypto till registerabstraktionen, aldrig
  tvärtom.

`SyntheticSignatureProvider` i konformanssviten implementerar båda gränssnitten för reproducerbara tester.
Den ska aldrig användas som produktions- eller bevissäkerhet.

## 6. Ansluta en adapter till sviten

Projektreferera `tests/Vdo.Register.Conformance` från adaptertestprojektet. Implementera fabriken:

```csharp
public sealed class MinAdapterFactory : IRegisterAdapterFactory
{
    public RegisterReference Register { get; } =
        new("postgresql", "00000000-0000-0000-0000-000000000001", "vdo-sql-register-v1");

    public IRegister Create() => SkapaLokalSyntetiskTestadapter(Register.Network);
}
```

Ärv den abstrakta sviten och sätt en unik adaptertrait på den konkreta klassen:

```csharp
[Trait("Adapter", "MinAdapter")]
public sealed class MinAdapterTests : RegisterConformanceTests
{
    public MinAdapterTests() : base(new MinAdapterFactory()) { }
}
```

Fabriken ska skapa en isolerad lokal testinstans per testklassinstans och ange samma registerbindning som
adaptern accepterar. Testfallen får inte ändras, döljas eller inaktiveras för ett visst spår. Metatestet
`Concrete_adapter_inherits_every_core_case_and_declares_adapter_trait` misslyckas om ett kärntest inte ärvs
oförändrat eller om traiten saknas. Sviten tillåter `pending` och pollar kvittot i ett begränsat intervall.

Kör exempelvis:

```text
dotnet test tests/MinAdapter.Tests/MinAdapter.Tests.csproj --configuration Release --filter Adapter=MinAdapter
```

För referensadaptern är motsvarande kommando:

```text
dotnet test tests/Vdo.Register.Memory.Tests/Vdo.Register.Memory.Tests.csproj --configuration Release --filter Adapter=Memory
```

## 7. Minnesreferensens särskilda garantier

`MemoryRegister` låser läsning och skrivning av sitt interna tillstånd. Huvudkontroll, append, kvitto,
idempotenslagring och global replayposition sker under samma skrivlås, vilket ger compare-and-set-semantik.
Kvittot är omedelbart `final`, har `role: authoritative` och innehåller `details.test_only: true` samt en
stabil `register_sequence`. Observationstiden kan injiceras med `TimeProvider` för deterministiska tester.

En ny adapterinstans är tom. Minneskvittot är testdata och inget beständigt eller oberoende bevis.

## 8. Önskemål mot Vdo.Core

Ingen P01-ändring eller blockerande P01-bugg behövdes. Två icke-blockerande framtida förbättringar kan
övervägas i respektive ägarpaket:

1. Ett publikt, versionsstyrt stöd för kanoniska registerkommando-DTO:er skulle kunna ersätta den lokala
   request-mappningen om fler komponenter behöver exakt samma JSON-representation.
2. En gemensam adapter för P02:s riktiga signeringskomponent bör återanvända ovanstående preimage-API utan att
   duplicera domänseparatorer eller hashberäkningar.

## Tolkningar

1. **Asynkron form:** Arkitekturens operationsnamn behålls exakt; `Task` och `CancellationToken` är den
   C#-specifika transportformen.
2. **Felform:** Lyckade anrop returnerar DTO:er. Registeravvisanden använder `RegisterException.ErrorCode`;
   `not_found` är alltså inte ett tomt lyckat svar.
3. **Säkra felinnehåll:** Publika meddelanden är fasta per felkod. Endast `object_id`, `event_hash`, `sequence`,
   `expected_previous_hash`, `actual_head_event_hash` och `actual_head_sequence` tillåts som feldetaljer.
4. **Request-hash:** Adaptern, inte klienten, beräknar hashen. Operationsnamnet och idempotensnyckeln ingår i
   hela begäran, vilket förhindrar återanvändning mellan operationer.
5. **Lagrad idempotens:** Endast committade skrivresultat lagras som idempotensresultat. Avvisade begäran skapar
   varken händelse eller ny idempotenspost.
6. **Förlorande Transfer:** Varje Transfer vars förväntade huvud inte längre är aktuellt behandlas som
   förlorad huvudkonkurrens och ger `conflicting_transfer`. Motsvarande Revoke ger `stale_head`.
7. **Felaktiga innehåll:** Fel sekvens, föregångare eller revoke-aktör ger `invalid_event`; Transfer från annan
   än aktuell innehavare ger `wrong_owner`. En annan registerbindning än adapterinstansens ger `policy_denied`.
8. **Sid- och markörfel:** Ogiltig `afterSequence`, gräns eller replaymarkör ger `invalid_event`, eftersom
   arkitekturen inte har en separat `invalid_request`-kod.
9. **Replayinnehåll:** Varje replaypost bär både objekt och händelse så att en konsument kan återställa en tom
   lokal instans utan en extra objektläsning per händelse. Minnesmarkören är `m:` plus global position.
10. **Syntetisk profil:** Testsignaturen är deterministisk men inte kryptografisk. Den använder P01:s tillåtna
    suitefält endast för att hela registersemantiken ska kunna provas parallellt med P02.
11. **Pollning:** Sviten väntar högst 100 gånger med 10 ms mellan läsningar på `pending`. Detta är en testgräns,
    inte ett produktions-SLA eller ett krav på ett visst adaptersvar inom en sekund.
12. **Minnesfinalitet:** `final` betyder här endast att den lokala, trådsäkra skrivningen är synlig. Det finns
    inga påståenden om processöverlevnad, replikering eller beständiga bevis.

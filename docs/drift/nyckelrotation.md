---
title: "Nyckelrotation och kompromettering"
date: 2026-12-08
status: "Implementerad historisk offlineverifiering med tillitsarkiv v1 och v2"
---

# Nyckelrotation och kompromettering

## Garanti och tidsmodell

Ett exporterat `vdo-proof-v1` behåller sina ursprungliga nyckelreferenser och signaturer vid rotation.
Offlineverifieraren använder händelsens egen tid, inte väggklockan vid verifieringen:

- `valid_from` är inklusiv och `valid_to` exklusiv: intervallet är `[valid_from, valid_to)`.
- En signatur utanför det intervallet avvisas även om den är matematiskt korrekt.
- I `vdo-trust-archive-v2` markerar `compromised_from` tidpunkten `T`. Nyckeln avvisas för händelser
  **vid och efter** `T`, men inte före `T`. Giltighetsintervallet måste dessutom vara uppfyllt.
- En senare kompromettering ändrar därför inte ett tidigare godkänt historiskt resultat för händelser före `T`.
  Resultatet är fortfarande `VALID_AS_EXPORTED`, inte ett besked om aktuell säkerhet eller registertillstånd.

Tillitsarkiv v1 har inget kompromissfält och läses med oförändrad v1-semantik. Arkivformatet v2 lägger till det
obligatoriska, nullbara fältet `compromised_from` på varje nyckelpost. Ett v1-arkiv får inte tyst tolkas som v2.
Objekt-, händelse-, kvitto- och bevisformaten är oförändrade. Arkivets heltalsfält `version` är versionsräknaren
för utgiven arkivfil och är inte samma sak som formatsuffixet `v1`/`v2`.

## Förbereda en ny nyckelgeneration

Kommandot `trust-entry` skapar en v1-kompatibel nyckelpost från en uttryckligen angiven publik nyckel. Det läser
eller genererar ingen privat nyckel och gör inga nätverksanrop:

```text
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- trust-entry --public-key <base64url-publik-nyckel> --suite ed25519 --role issuer --network <installations-id> --valid-from 2027-01-01T00:00:00.000Z --valid-to 2028-01-01T00:00:00.000Z > ny-nyckelpost.json
```

`key_id` härleds som `vdo-key:` följt av base64url för SHA-256 av de råa publika nyckelbytesen. Rollen är
`issuer`, `owner`, `register` eller `exporter`. Kontrollera den publika nyckeln och tiderna genom en oberoende,
autentiserad kanal innan posten införs. Lägg till `"compromised_from": null` i posten för ett v2-arkiv.

Vid arkivuppdatering:

1. Behåll samtliga gamla nycklar som behövs för objektets hela historik. Två poster med samma `key_id` avvisas.
2. Kontrollera exakt `suite`, `public_key`, `role` och `network`. En ägarsignatur kräver rollen `owner`,
   issue/revoke `issuer`, registerkvitto `register` och bevissignatur `exporter`.
3. Överlappande giltighetsperioder är tillåtna. En lucka är också representerbar, men en händelse i luckan avvisas.
4. Om fältet `successor` används måste efterträdaren finnas i samma arkiv, ha samma roll och nät samt börja exakt
   när företrädarens `valid_to` slutar. En kedja får inte vara cyklisk.
5. Öka arkivets `version` med exakt ett vid kontrollerad ersättning. `VdoTrustArchiveStore` stoppar replay,
   rollback och versionsluckor i processen. Separata CLI-körningar väljer arkiv explicit med `--trust` och har
   ingen beständig rollback-databas.

## Rotera respektive roll

### Utfärdare

Objektets `issuer` och issue-händelsen använder den gamla nyckeln. Lägg in den nya utfärdarnyckeln med rollen
`issuer` och sätt gamla nyckelns `successor` till dess `key_id`. En senare revoke-händelse kan då använda den nya
nyckeln. Offlineuppspelningen godkänner bara en aktör som nås genom denna uttryckliga efterträdarkedja och som är
giltig, inte komprometterad samt behörig vid revoke-tiden. En godtycklig annan utfärdarnyckel räcker inte.

Denna historiska verifieringsregel ändrar inte skrivkontraktet i befintliga registeradaptrar. Deras vanliga
uppspelning utan tillitsarkiv kräver fortfarande objektets ursprungliga utfärdare för revoke. Produktionsskrivning
med roterad utfärdaraktör kräver därför en separat styrd adapterändring; P14 påstår inte att den är aktiverad.

### Innehavare

Normal rotation är en vanlig signerad `transfer` från nuvarande innehavare till den nya nyckeln. Nästa transfer
signeras av den nya innehavaren. Gamla och nya ägarnycklar behålls i arkivet med sina respektive giltighetstider.
En förlorad gammal nyckel kan inte signera rotationsöverlåtelsen; ingen osignerad återställning ingår.

### Registerkvitto

Varje kvitto verifieras mot sin egen `observed_at`. Vid rotation finns både gamla och nya registersigneraren kvar
med rollen `register` och exakt samma nät som kvittot. Äldre kvitton signeras inte om. Exporten ska innehålla de
kvitton som krävs av registerprofilen och minst ett slutligt auktoritativt kvitto för huvudet.

### Exportbevis

Varje export signerades av en exportnyckel som var giltig vid just sin `exported_at`. En gammal export behåller sin
gamla exportör och signatur; en ny export använder den nya nyckeln. Båda kan verifieras samtidigt om arkivet
innehåller båda generationerna. En export på eller efter gammal nyckels `valid_to` avvisas.

## Hantera en kompromettering

1. Fastställ och dokumentera tidpunkten `T` utifrån tillgängliga bevis. Verktyget kan inte upptäcka den tidpunkten
   och skapar ingen oberoende tidsattest.
2. Använd `vdo-trust-archive-v2` och sätt exakt den drabbade nyckelpostens `compromised_from` till `T` i UTC med
   millisekundform. Ändra inte gamla signaturer eller bevis.
3. Behåll posten så att händelser före `T` fortfarande kan verifieras. Händelser vid/efter `T` ger
   `invalid_signature`; rapportens `detail` anger berörd nyckel och händelse- eller kvittoindex när felet är
   kopplat till historiken.
4. Rotera till en oberoende ny nyckelgeneration. Återkalla berörda objekt enligt verksamhetens separata policy.
   Nyckelkompromettering och objektåterkallelse är inte samma operation.
5. Kontrollera både gränsfallen: en händelse omedelbart före `T` ska godkännas om giltighetsintervallet är
   uppfyllt, och en händelse exakt på `T` ska avvisas.

## Vad verifieraren måste få

Ge verifieraren det oförändrade beviset och ett komplett, autentiserat tillitsarkiv som omfattar varje historisk
utfärdar-, ägar-, register- och exportnyckel som faktiskt används. Saknas en gammal nyckel avvisas beviset; en
inbäddad publik nyckel eller en efterträdare används inte som dold ersättning. För Fabric krävs dessutom det
separata MSP-arkivet enligt [offlineverifiering](offlineverifiering.md).

Lokal kontroll av de deterministiska rotationsvektorerna:

```text
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- verify test-vectors/offline/rotation/rotated-history.vdo-proof.json --trust test-vectors/offline/rotation/trust-archive-v2.json --json
dotnet run --project src/Vdo.Cli/Vdo.Cli.csproj --configuration Release -- verify test-vectors/offline/rotation/rotated-history-legacy-exporter.vdo-proof.json --trust test-vectors/offline/rotation/trust-archive-v2.json --json
```

Katalogen innehåller även kompromiss-, gap-, felrolls-, dubblett-, saknad-nyckel- och manipuleringsvektorer.
Samtliga använder syntetiska nycklar som härleds vid testkörning; inga privata nycklar lagras.

## Skydda arkivfilen

Tillitsarkivet är en lokal policyfil, inte ett signerat bevis. Dess integritet och autenticitet måste skyddas av
driftens filrättigheter, granskning och distributionskanal. Strukturella manipulationer som brutet nyckel-ID,
dubbletter eller ogiltiga efterträdare avvisas. En avsiktligt ändrad policytid kan däremot inte skiljas från en
legitim uppdatering enbart med arkivfilen. Lämna därför endast arkiv från en betrodd källa till verifieraren.

## Uttryckligen inte omfattat

- HSM, nyckelserver, hemlighetslagring eller automatisk nyckelgenerering.
- Automatisk/autentiserad distribution, signerade rotationskvitton eller beständig rollback-detektion mellan CLI-körningar.
- Onlinekontroll av återkallelse, aktuellt registertillstånd, aktuell ägare eller aktuell kedjefinalitet.
- Oberoende tidsstämpelmyndighet eller automatisk fastställande av kompromisstiden `T`.
- Produktionsmogen utfärdarrotation i registeradaptrarnas skrivväg; se begränsningen ovan.

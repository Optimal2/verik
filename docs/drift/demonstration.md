---
title: "Lokal demonstration med verklig tjänst P10"
date: 2026-12-08
status: "Implementerad mot Vdo.Service och Vdo.Cli"
---

# Lokal demonstration med verklig tjänst

## Syfte och avgränsning

`Vdo.Demo` är ett lokalt demonstrationsgränssnitt för syntetiska certifikat. Ett kommando startar både
ASP.NET Core-värden för gränssnittet och den verkliga `Vdo.Service` i samma process. Tjänsten lyssnar på en
egen slumpad loopbackport. Gränssnittet lyssnar normalt på `http://127.0.0.1:5090` och accepterar bara en
HTTP-adress på localhost eller en loopbackadress.

Demo-värden använder `Vdo.Core` och `Vdo.Crypto` för att skapa och signera verkliga objekt och händelser. Den
skickar dem till `Vdo.Service` med utvecklarautentisering och unik `Idempotency-Key`. Offlinekontrollen kör
`Vdo.Cli.VdoCliApplication.Run` i processen. Dess resultat, stabila koder och tekniska mätdata returneras oförändrade,
medan rapportens prose-fält omvandlas till språknycklar före webbläsaren. Ingen kryptografisk eller registerkontroll
implementeras i JavaScript.

Alla identiteter är syntetiska: **Utfärdare Demo AB**, **Alice**, **Bob** och **Carol**. P-256-nycklar,
exportnyckel, registernyckel och tillitsarkiv genereras vid varje ny session genom tjänstens `--dev-keys`.
De skrivs i en unik katalog under `VERIK_TEST_SCRATCH` när den finns, annars under den temporära `vdo-demo`-katalogen.
Nyckelkatalogen städas när demon avslutas. Privata nycklar returneras aldrig till webbläsaren och får inte
commitas. Inga verkliga certifikat, kunduppgifter, adresser, tillgångar eller hemligheter används.

## Starta med ett kommando

Kör från repots rot med den pinnade .NET 10 SDK:n:

```powershell
dotnet run --project src/Vdo.Demo/Vdo.Demo.csproj --configuration Release
```

Öppna `http://127.0.0.1:5090`. Stoppa demon med Ctrl+C. En annan lokal port kan väljas utan att exponera något
externt gränssnitt:

```powershell
dotnet run --project src/Vdo.Demo/Vdo.Demo.csproj --configuration Release -- --Demo:Url http://127.0.0.1:5091
```

Minnesadaptern är standard och kräver ingen lokal databas. Den är omedelbart `final` men varken beständig eller
en produktionsgaranti. Statusfältet visar alltid det verkliga svaret från `GET /v1/register`: adapter, track,
nät, protokoll, finalitetsregel och beständighet.

### Explicit alternativ: hybridsignatur

Demon kan visa den valfria profilen utan att ändra standardbeteendet:

```powershell
dotnet run --project src/Vdo.Demo/Vdo.Demo.csproj --configuration Release -- --hybrid-signature
```

Alternativet aktiverar `ed25519-mldsa44-v1` för de syntetiska utfärdar-, innehavar- och exportnycklarna. Ed25519- och
ML-DSA-44-nycklar genereras separat vid sessionen. Objektets `issuer_signature` och exportens `proof_signature` visar
profilidentifieraren i den tekniska JSON-vyn. **Exportera och verifiera** och **Stoppa tjänsten och verifiera igen**
kör samma verkliga offlineverifierare och kräver båda signaturkomponenterna. Registerkvittot och det isolerade
SQL-/ScooterCoin-ankarflödet använder oförändrade adapterregler; inget externt nät kontaktas.

Utan flaggan är demon oförändrad och skapar inga ML-DSA-signaturer. Äldre bevis blir inte kvantresistenta genom att
flaggan används. Demon är inte produktionssäker nyckelhantering, och plattformsstöd gäller bara där hybridtesterna
har körts enligt `arkitektur.md` avsnitt 4.2.1.

### Bygg ett fristående demopaket till en kollega

Byggmaskinen behöver PowerShell 7 och repots pinnade .NET SDK. Mottagaren behöver varken repot, .NET SDK eller
nätverk. Skapa osignerade, fristående paket för Windows x64, macOS Arm64, macOS x64 och Linux x64 med:

```powershell
pwsh -NoProfile -File scripts/publish-demo-bundle.ps1
```

Välj en eller flera plattformar med exempelvis `-Runtime win-x64` eller `-Runtime osx-arm64,osx-x64`. Skriptet
skapar `artifacts/demo-bundle/<rid>/`, en `verik-demo-<rid>.zip` per plattform och motsvarande `.zip.sha256`.
Katalogen och binärerna är git-ignorerade. Zip-posterna har en deterministiskt sorterad fillista och fasta
metadata-tidsstämplar. `START-HERE.txt` anger källcommit men ingen byggtid.

Varje paket innehåller demon, offlineverifieraren `vdo`, tillgängliga engelska guider samt ett syntetiskt
exporterat bevis med publikt tillitsarkiv. Publiceringen skapar exemplet genom demon riktiga HTTP-flöde
utfärda→överlåt→exportera och verifierar det med den publicerade CLI:n. En hygienkontroll stoppar paketet om någon
fil innehåller byggmaskinens reposökväg, användarprofilsökväg, användarnamn eller datornamn. Debug-symboler ingår inte,
så källsökvägar läcker inte genom PDB-filer.

Ge kollegan zipen och SHA-256-filen. Efter uppackning visar `START-HERE.txt` exakt startkommando, engelsk
loopbackadress, stoppkommando och en enrads offlineverifiering. För macOS framgår uttryckligen att paketet är
osignerat och inte notariserat, hur körbitar sätts och hur karantänattributet tas bort för den lokala byggningen.
Demon lägger genererad arbetsdata under användarens app-data, med användarens temp som reserv, aldrig i paketet.
Sessionskatalogen tas bort vid normal avslutning.

`DemoBundleTests` publicerar bara aktuell plattform, startar den publicerade demon på en tillfällig loopbackport,
kör status samt utfärda→överlåt→exportera över HTTP, verifierar både exporten och det medföljande exemplet med den
publicerade CLI:n, packar upp zipen för körprovet och kontrollerar att paketkatalogen inte ändras och att
hygienkontrollen passerar. Testet tog cirka 20–25 sekunder isolerat på den uppmätta Windows-byggmaskinen, men
publiceringen kan överstiga 60 sekunder när alla testassemblies körs parallellt. Det är därför opt-in via traiten
`KraverDemoBundle=true`. Aktivera det i den lokala grinden med `-MedDemoBundle`, eller kör enbart testet med:

```powershell
dotnet test tests/Vdo.Demo.Tests/Vdo.Demo.Tests.csproj --configuration Release --filter KraverDemoBundle=true
```

Att bygga en annan plattforms körbara filer är inte ett körtest av den plattformen. Kör samma opt-in-test på
respektive macOS- eller Linux-plattform innan ett kört resultat påstås där.

### Välj språk

[English version of the five-minute demo script](demonstration.en.md).

Gränssnittet har en tangentbordsåtkomlig **EN | SV**-växlare i sidhuvudet. Ett giltigt `?lang=en` eller
`?lang=sv` i adressen styr det första valet. Annars används det senast sparade valet i webbläsarens
`localStorage`, och utan sparat val blir språket svenska om webbläsarens språklista innehåller svenska, i annat
fall engelska. Valet sparas när det ändras. Ett byte uppdaterar dokumentets `lang`, alla synliga texter och
hjälpmedelsannonseringar utan omladdning; session, tidslinje, resultat och teknisk JSON finns kvar. Stabila koder,
format, hashar och de syntetiska identitetsnamnen översätts inte.

### Välj adapter i gränssnittet

Väljaren **Välj registeradapter** erbjuder **Minne**, **ScooterCoin (simulator)** och **Fabric (simulator)**. Ett byte
stoppar den inbyggda tjänsten, rensar sessionen och startar en ny verklig tjänst på vald adapter med nya syntetiska
identiteter, nycklar och objekt. Det finns ingen mockväg i webbläsaren. Statusfältet visar efter bytet det nya
verkliga svaret från `GET /v1/register`.

PostgreSQL är avaktiverat i väljaren tills demo-värden uttryckligen har fått en lokal anslutningssträng. Orsaken visas
i en rad bredvid valet. Båda kedjevalen är processinterna simulatorer utan nod, Docker eller extern endpoint.

### PostgreSQL-pass-through

Förbered en tom, migrerad lokal databas enligt `docs/drift/postgresql.md`. Skicka anslutningen som lokal
konfiguration utan att lagra den i repot:

```powershell
dotnet run --project src/Vdo.Demo/Vdo.Demo.csproj --configuration Release -- --register postgresql --Register:PostgreSql:ConnectionString "Host=127.0.0.1;Database=vdo_demo;Username=vdo_demo"
```

Utan obligatorisk lokal konfiguration stoppar starten med ett tydligt adapterfel. Det finns ingen fallback till
minne. Återställning skapar nya syntetiska nycklar, ett nytt installationsnät och nya objekt. Den raderar eller
uppdaterar aldrig gamla databasrader.

### Lokal ScooterCoin-simulator

```powershell
dotnet run --project src/Vdo.Demo/Vdo.Demo.csproj --configuration Release -- --register scootercoin
```

Detta väljer tjänstens processinterna `scootercoin-simnet`. Ingen nod, extern kedja, börs eller explorer
kontaktas. Demon kräver djup två och minear inte automatiskt vid skrivning. Efter utfärdande är det verkliga kvittot
`pending` vid djup noll. **Minera ett block** inkluderar transaktionen och visar transaktions-id, blockhöjd/hash,
en bekräftelse av två samt Merkle-grenens längd. Kvittot är fortfarande `pending`. Minera en gång till för `final`.

När ankaret finns i ett block ersätter **Reorganisera spetsen** tillräckligt många simulatorblock för att orphanera
det. Transaktionen återgår till mempoolen, inkluderingsfälten försvinner och kvittot blir `pending`. Två nya block
sätter samma transaktion i ersättningsgrenen och gör den `final` igen. Kontrollerna visas bara för ScooterCoin och
anropar samma processinterna kedja som den verkliga tjänsten använder.

Panelen skiljer tre begrepp:

- ett **hashkvitto** visar att en hashcommitment ingår i ett simulerat block vid observerat djup;
- det **auktoritativa registret** avgör objektets enda huvud enligt sin adapterregel;
- en **klientvaliderad transfer** kräver kontroll av signaturer, historik och objektutgångar, inte bara ett block.

Ett block eller hashkvitto bevisar därför inte ensamt ägande, certifikatets sanningshalt eller ett auktoritativt
godkännande. I det aktiva ScooterCoin-spåret används det klientvaliderade transferprotokollet; ett rent ankare
presenteras inte som en ersättning för det.

## Fem minuters demo

Ladda sidan och peka först på adaptervalet och den beständiga statusraden. Säg att ett val startar om den verkliga
tjänsten med en helt ny session och att statusraden visar den adapter som tjänsten faktiskt valt.

| Tid | Klicka | Observera och säg |
|---|---|---|
| 0:00–0:40 | **Utfärda syntetiskt certifikat** | ”Utfärdare Demo AB och Alice är syntetiska, men objektet, P-256-signaturen och registret är verkliga implementationer.” Visa objekt-ID, utfärdare, register och sekvens 0. Öppna **Visa tekniskt** för det signerade `POST /v1/objects`-anropet och `CommitResult`. |
| 0:40–1:20 | **Överlåt till Bob** | ”Alice signerar från huvudet. Historiken är append-only.” Visa både issue och transfer, Bob som aktuell innehavare samt att Alice:s nya försök nekas med `wrong_owner`. |
| 1:20–2:20 | **Exportera och verifiera**, därefter **Ladda ned originalbevis** | ”Detta är ett signerat `vdo-proof-v1` från tjänsten.” Visa P06:s `VALID_AS_EXPORTED`, exporttid och obligatoriska varning att nuvarande registertillstånd inte kontrollerats. |
| 2:20–3:00 | **Stoppa tjänsten och verifiera igen** | ”Den verkliga HTTP-tjänsten är nu stoppad. Samma fil och samma lokala tillitsarkiv ger samma historiska resultat utan tjänsteanrop.” Onlineåtgärder nekas tills en ny session väljs. |
| 3:00–3:50 | **Verifiera manipulerad kopia** | ”Endast DEMO-1 till DEMO-2 ändrades i kopian.” Visa rött `INVALID`, stabil felkod och P06:s icke-noll-slutkod i teknisk vy. Klicka **Verifiera orört original** och ladda gärna ned båda filerna: originalet är oförändrat och fortfarande `VALID_AS_EXPORTED`. |
| 3:50–4:35 | **Starta konkurrensprovet** | Om tjänsten är stoppad skapar demon först en ny session och utför steg 1–2 igen genom verkliga anrop. ”Bob signerar till Alice och Carol från samma huvud. Exakt en vinner.” Visa `conflicting_transfer`, endast vinnaren i historiken och en aktuell innehavare. |
| 4:35–5:00 | **Återkalla objektet** | ”Utfärdaren kan avsluta historiken men inte radera den.” Visa att senare transfer ger `revoked`, att ny export har `state: revoked` och att P06 uttryckligen säger att historisk giltighet inte godkänner fortsatt användning. |

Om ScooterCoin-simulatorn är aktiv, använd några sekunder av steg 1 eller 5 för att läsa panelens faktiska
block- och djupvärden och upprepa skillnaden mellan hashkvitto, auktoritativt register och klientvaliderad transfer.

## Kvittopanel och adaptergarantier

**Aktuellt objekts registerkvitto** visar fält från det verkliga signerade kvittot; JavaScript konstruerar inga
ersättningsvärden. **Visa kvittots råa JSON** visar hela kvittot. Minne beskrivs som ett signerat testkvitto i
processen. Fabric visar transaktions-id, valideringskoden `VALID`, blocknummer och endorserande organisationer.
PostgreSQL visar den serialiserbara isoleringsdeklarationen när adaptern är uttryckligen konfigurerad.

Kolumnerna **Vad den bevisar** och **Vad den inte bevisar** följer adaptertabellen i `docs/en/overview.md`. Ett test
jämför varje engelsk rad med ordboken så att dokumentet och demon inte kan divergera utan att testet misslyckas.

## Återställning och tjänstestopp

**Återställ demon** avslutar den inbyggda tjänsten, rensar sessionsvyn och startar en ny syntetisk session med
nya nycklar. Minne och simulator får tomma register. PostgreSQL behåller all data; nästa utfärdande skapar nya
objekt. Ladda ned ett bevis som ska sparas före återställning.

Tjänstestoppet i steg 3 är avsiktligt och varar till återställning. ASP.NET Core-värdens livstid kan inte
återupptas efter `StopAsync`, och demon påstår inte att ett nytt minnesregister skulle innehålla den gamla
historiken. Konkurrensknappen gör därför en synlig ny förberedelse i stället för en dold omstart med påstådd
beständighet.

## Vad demon bevisar

- Utfärdande, transfer, konkurrens och revoke körs genom P07:s verkliga API och valda registeradapter.
- Affärssignaturer skapas med `Vdo.Crypto`; tjänsten och registret verifierar dem mot det genererade tillitsarkivet.
- Historik och aktuell innehavare läses från registret efter skrivning.
- Exporten är tjänstens signerade `vdo-proof-v1`, inte ett JSON-objekt byggt i webbläsaren.
- Offlineutfallet kommer från P06:s verkliga verifierare och fungerar efter att tjänsten stoppats.
- Sabotagekopian skiljer sig exakt en byte från originalet; originalfilen ändras inte.
- Fel visar API:ts eller verifierarens stabila kod och en förklaring på valt språk. Råa lokala anrop finns bakom
  **Visa tekniskt**; serverns textfält representeras av nycklar som översätts i webbläsaren.

## Vad demon inte bevisar

- `VALID_AS_EXPORTED` säger inget om nuvarande registertillstånd, claimens verksamhetssanning eller ett externt
  originals innehåll.
- Ett historiskt giltigt bevis med `state: revoked` godkänner inte fortsatt användning.
- Utvecklarheadern är inte produktionsautentisering, tenantisolering eller behörighetsmatris.
- Temporära utvecklarnycklar är inte produktionssäker nyckelhantering.
- Minne och simulator är inte beständiga. PostgreSQL-kvittot är en operatörsattestation och inte oberoende av
  databasadministratören.
- ScooterCoin-simulatorn bevisar inget huvudnät eller någon extern kedjetillgänglighet.

## Kända luckor

- P06 accepterar bara adapterkvitton med uttrycklig offlineprofil. Om den valda adapterns profil saknas visar
  demon det verkliga `INVALID`-resultatet med `unsupported_version`; inget grönt resultat hittas på.
- P07 exporterar huvudets auktoritativa kvitto. Kompletterande ankare ingår inte; ScooterCoin-kontrollerna ändrar
  endast den lokala simulatorns block och läser därefter adapterns verkliga kvitto.
- Ett stopp kräver återställning före nya onlineåtgärder. Automatisk konkurrensförberedelse ersätter den gamla
  sessionen och dess tidigare nedladdningslänkar.
- Produktionssäker autentisering, TLS, nyckelarkiv, HSM, rotation och driftövervakning ingår inte.

## Verifiering

Från repots rot:

```powershell
dotnet test tests/Vdo.Demo.Tests/Vdo.Demo.Tests.csproj --configuration Release
pwsh -NoProfile -File scripts/local-ci.ps1 -Snabb -MedScooterCoinSim -MedFabricSim
```

Testsuiten använder `WebApplicationFactory` för demo-värden men startar den verkliga `Vdo.Service` på Kestrel
och loopback. Den täcker samtliga P10-acceptansrader, revoke, stopp före offlinekontroll, exakt en saboterad byte,
originalhash, verklig konkurrens, reset, adaptervillkorad panel, rå teknisk JSON, tillgänglighet, båda språken,
språkval och ordboksnycklar samt innehållsgranskning.
PostgreSQL-testet använder en separat temporär lokal databas när `initdb` och `pg_ctl` finns. Utan binärer markeras
det som överhoppat med orsak och räknas aldrig som godkänt. ScooterCoin-testet använder den inbyggda lokala
simulatorn utan extern miljö.

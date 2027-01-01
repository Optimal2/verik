# Lokal CI-grind

## Syfte

Den lokala CI-grinden är den fullständiga kontrollen före integration i Verik. GitHub Actions-flödet i
`.github/workflows/ci.yml` bygger och kör standardsviterna; den lokala grinden kör dessutom sårbarhetssökning,
repositoryhygien, vektorkontroll och de uttryckligen aktiverade tillvalssviterna. Alla steg körs lokalt mot
syntetiska data. Grinden installerar ingenting, kräver inte administratörsrättigheter och startar,
stoppar eller konfigurerar aldrig några tjänster. Den enda nätverksåtkomsten är NuGet-restore och
paketens sårbarhetsmetadata.

## Körning

Kör från valfri katalog; skriptet hittar repositoryroten utifrån sin egen sökväg:

```text
pwsh -NoProfile -File scripts/local-ci.ps1
```

Snabbare vardagskörning utan den separata sårbarhetssökningen:

```text
pwsh -NoProfile -File scripts/local-ci.ps1 -Snabb
```

`-Snabb` hoppar endast över `dotnet list package --vulnerable`. Restore körs fortfarande och en
NuGet-varning av typen NU1901–NU1904 fäller grinden även i snabbläget.

Lokala tillvalssviter aktiveras uttryckligen:

```text
pwsh -NoProfile -File scripts/local-ci.ps1 -MedPostgres -MedScooterCoinSim -MedFabricSim
```

Växel startar inte PostgreSQL eller simulatorn. Den inkluderar bara tester som redan kan köras mot en
lokal miljö som den som kör grinden har förberett separat. `-MedFabricSim` kör även `go test ./chaincode/fabric/...`;
om Go saknas markeras chaincodesteget uttryckligen som överhoppat och inte godkänt. Fabric-live-testerna med
`KraverFabricNat=true` väljs alltid bort i denna grind och kräver den separata proceduren i `fabric.md`. Utan växeln filtreras motsvarande svit bort och
skriptet skriver uttryckligen `SVIT ÖVERHOPPAD`. En bortfiltrerad eller överhoppad svit räknas aldrig
som godkänd. Även ett enskilt test som xUnit markerar som överhoppat redovisas som överhoppat i
TRX-sammanfattningen, inte som godkänt.

På Linux/WSL används:

```text
bash scripts/local-ci.sh -Snabb
```

Bash-skriptet delegerar till `pwsh` när det finns. Utan `pwsh` är det ett uttryckligt fallback-läge som
endast kontrollerar SDK, bygger och kör tester med TRX. Sårbarhetssökning, repositoryhygien och
vektorkontroll kräver då en separat PowerShell-körning.

## Steg och resultat

Varje steg mäts separat och skrivs ut med varaktighet. Grinden stoppar vid första fel och lämnar en
icke-noll slutkod.

1. **Verktyg:** `dotnet --list-sdks` jämförs med `global.json`. En SDK i samma feature band som den
   pinnade versionen, eller ett senare band enligt `latestFeature`, krävs. Vald SDK skrivs ut.
2. **Restore och sårbarheter:** central pakethantering och exakt pinnade versioner kontrolleras i
   `Directory.Packages.props`. Därefter körs `dotnet restore Vdo.slnx`. Om inte `-Snabb` används körs
   även `dotnet list Vdo.slnx package --vulnerable --include-transitive`. Ett fynd, ett otydligt
   resultat eller ett kommandofel fäller grinden.
3. **Bygge:** `Vdo.slnx` byggs i Release utan ny restore och med alla varningar som fel.
4. **Tester:** alla testprojekt i lösningen körs i Release utan ombyggnad. TRX-filerna sparas under
   den ignorerade katalogen `artifacts/local-ci/test-results/`. Skriptet skriver en rad per
   testassembly med körda, godkända, felaktiga och överhoppade tester. Noll körda tester i en assembly,
   en avbruten testvärd, saknad TRX-sammanfattning eller ett TRX-utfall som inte är `Completed` fäller
   grinden.
5. **Repositoryhygien:** alla filer under `docs/` och `test-vectors/` måste vara giltig UTF-8 utan BOM
   och ha LF utan CR/CRLF. Ingen spårad fil får vara större än 1 MB. Spårade `*.pfx`, `*.key`, `*.pem`,
   `wallet.dat` och `.env` nekas. Två små, dokumenterade mönster letar efter mainnet-konfiguration för
   adressprefix och icke-syntetiska RPC-lösenord i konfigurationstilldelningar. Exakt undantag för
   syntetiska fixturer skrivs som `regelnamn|relativ/sökväg` i
   `scripts/local-ci-hygien-allowlist.txt`; undantag gäller inte övriga hygienkontroller.
6. **Guldvektorer:** efter testerna körs `git diff --exit-code -- test-vectors`. Om ett testprojekt
   exponerar en vektorgenerator ska dess tester regenerera vektorerna före detta steg. Ändrade eller
   nya ospårade vektorer fäller grinden. En avsiktlig formatändring kräver en ny formatversion, aldrig
   en tyst ändring av en befintlig vektor.

Slutraden `LOKAL CI-GRIND GODKÄND` kommer först efter alla sex steg. Sammanfattningen upprepar stegens
mätta tider och assemblyernas testantal.

## Kärnacceptans

`tests/Vdo.Acceptance.Tests` använder endast `Vdo.Core`, `Vdo.Crypto`,
`Vdo.Register.Abstractions` och `Vdo.Register.Memory`. Nycklarna skapas vid testtillfället från
uttryckligt syntetiska testetiketter. Sviten täcker:

- issue → transfer → transfer → revoke i minnesregistret;
- export av objekt, historik och slutkvitton samt full kryptografisk omverifiering från exporterade
  bytes och ett uttryckligt tillitsarkiv, utan registret som datakälla;
- sabotage av claim, mottagare, `previous_hash`, `event_hash`, kvittodetaljer och proof-signatur;
- två verkligt samtidiga transfers från samma huvud med exakt en vinnare;
- serialisering och återuppbyggnad av minnesregistrets exporterade tillstånd med identiska huvud-,
  händelse- och kvittohashar.

Alla tester i projektet har trait `Kategori=Karna`. Kör projektet separat med:

```text
dotnet test tests/Vdo.Acceptance.Tests/Vdo.Acceptance.Tests.csproj --configuration Release
```

## Nya paket kopplar in sina tester

1. Lägg testprojektet i `Vdo.slnx` och använd befintliga centrala paketversioner. Inga nya beroenden ska
   läggas till enbart för grinden.
2. Märk adapterkrav med `KraverPostgres=true`, `KraverScooterCoinSim=true` respektive `KraverFabricSim=true`.
   Utan motsvarande växel väljs dessa bort och rapporteras som överhoppade sviter. Kärnacceptansen ska behålla
   `Kategori=Karna`. En testassembly ska behålla minst ett nätverksfritt metadatatest när simulatorsviten
   filtreras bort.
3. Se till att varje assembly kör minst ett test när den väljs. En tom assembly eller avbruten testvärd
   är ett fel, inte ett godkänt resultat.
4. Lägg vektorgenerering i teststeget om paketet äger guldvektorer. Steg 6 kontrollerar därefter att
   genererade bytes överensstämmer med de committerade.
5. Behåll PostgreSQL- och ScooterCoin-miljöer lokala och syntetiska. Grinden får aldrig hantera deras
   tjänster eller ansluta till externa nät.

De tydligt namngivna platshållarna i `FuturePackagePlaceholders` ersätts av P05 för PostgreSQL-restore,
P07 för tjänsteexport och P09 för ScooterCoin-reorg. Platshållarnas skip-orsaker namnger respektive
paket. De får inte tas bort genom att påstå att funktionen redan är testad; den verkliga acceptansen
ska ersätta dem när paketet är integrerat.

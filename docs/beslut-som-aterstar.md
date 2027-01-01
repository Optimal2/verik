---
title: "Beslut som återstår för verifierbara digitala objekt"
date: 2026-12-08
status: "Öppna beslut före respektive implementations- eller driftgrinds"
---

# Beslut som återstår

## 1. Hur listan ska användas

Beteckningarna P01–P16 i texten är arbetspaket från projektets uppbyggnad. De förklaras i [docs/README.md](README.md).

`arkitektur.md` anger en rekommenderad version 1. Denna lista skiljer den rekommendationen från beslut som ännu inte har fattats. Ett implementationspaket får bygga och testa den rekommenderade profilen med syntetiska data, men får inte tyst ändra ett fryst protokoll eller påstå produktionsberedskap medan ett blockerande beslut är öppet.

**Redan beslutat och inte öppnat igen:** PostgreSQL först, samma registerkontrakt för samtliga adaptrar, exakt ett auktoritativt register per objekt, Fabric som separat flerpartsspår, ScooterCoin som opt-in utan kärnberoende, C#/.NET som rekommenderat kärnspråk samt förbudet mot huvudnätsåtgärder, konsensusändring, ny valuta, brygga, generell kontraktsmotor och automatiskt verkställande DAO i detta arbete.

Besluten D04–D09 bör stängas innan `vdo-object-v1` och `vdo-proof-v1` betraktas som **frysta och interoperabla**. Om ett annat alternativ väljs därefter krävs ny formatversion och nya guldvektorer.

## 2. Produkt, format och kärnprotokoll

### D01 — Produktnamn (avgjort)

Produktnamnet är Verik. Punkten står kvar så att numreringen D02–D24 är stabil.

### D02 — Verksamhetsschema för claims och payload

- **Alternativ:** (a) fria men strikt JSON-typade claims, (b) namngivna versionerade claims-scheman per certifikatstyp, (c) endast dokumenthash utan claims.
- **Rekommendation:** Börja med ett minimalt `demo-certificate-v1` för syntetiska tester och kräv namngivna, versionsstyrda JSON-scheman före verklig användning. Tillåt `payload: null` och extern filhash; lagra inte original eller personkänsliga uppgifter på publik kedja.
- **Blockerar:** Verklig certifikattyp, dataminimering, API-validering i P07 och användargränssnitt i P10. Blockerar inte syntetiska P01-formatprov.

### D03 — Tillitsankare och distribution av tillitsarkiv

- **Alternativ:** (a) direkt pinnade publika nycklar, (b) X.509-/PKI-hierarki, (c) kombination med pinnade root-nycklar och signerade nyckelrotationer.
- **Rekommendation:** Kombinationen (c). Pinnade root-/registernycklar för enkel lokal start, signerade rotationsposter med `valid_from`/`valid_to` och en versionerad, offlinekopierbar tillitsfil. En inbäddad nyckel ska aldrig bli betrodd bara för att den finns i beviset.
- **Blockerar:** Produktionsanvändning av P02/P06, utfärdar- och registerrotation samt verifiering efter att tjänsten avvecklats.

### D04 — Mottagarens godkännande vid transfer

- **Alternativ:** (a) endast nuvarande innehavares signatur, (b) mottagarens motsignatur före finalitet, (c) valfri policy per objekttyp.
- **Rekommendation:** Version 1 använder (a), alltså enpartsignerad `Transfer`. Om oönskade överlåtelser är ett verkligt problem, välj (c) i ett nytt format med obligatorisk policy och timeout-semantik i stället för att lägga till en tyst valfri signatur.
- **Blockerar:** Frysning av händelseschemat, plånboks-/API-flöde och P07. Rekommenderad v1 kan implementeras för syntetiska tester innan dess men ska märkas som ej fryst.

### D05 — Återkallelse, tillfällig spärr och giltighetstid

- **Alternativ:** (a) endast terminal `Revoke`, (b) terminal revoke plus utgångstid i objektet, (c) även reversibel spärr och nya operationer.
- **Rekommendation:** Välj (a) i minimal v1. Lägg till `not_before`/`expires_at` endast om certifikattypen behöver det; utskjut reversibel spärr till ett senare format eftersom den förändrar tillståndsmaskin och offlinegaranti.
- **Blockerar:** Slutligt objektschema, offlinepolicy och acceptans av återkallade objekt. P06 ska inte införa egen spärrlogik.

### D06 — Tid, förfall och historisk verifieringspolicy

- **Alternativ:** (a) verifiera signatur och policy vid varje händelsetid, (b) verifiera mot verifieringstillfället, (c) kräv extern tidsstämpelmyndighet.
- **Rekommendation:** Använd (a) för historik och rapportera separat om beviset uppfyller en vald policy vid `--at`/verifieringstillfället. Deklarerad händelsetid och registerobservationstid hålls isär. Inför ingen extern tidsmyndighet i första versionen.
- **Blockerar:** Exakt betydelse av `VALID_AS_EXPORTED`, nyckelrotation och framtida `expires_at`. P02/P06 behöver beslutet före produktionspolicy.

### D07 — Nyckelförlust, recovery och utfärdarrotation

- **Alternativ:** (a) ingen recovery utöver revoke, (b) förutdelegerade recovery-nycklar, (c) administrativ återutfärdelse med länk till det gamla objektet, (d) administratör ändrar ägare direkt i registret.
- **Rekommendation:** V1 tillåter endast normal nyckelrotation genom signerad `Transfer` samt revoke vid förlust. Om recovery krävs, välj (b) eller (c) i en ny protokollversion. Alternativ (d) avvisas eftersom det bryter den signerade historiken.
- **Blockerar:** Support för förlorade nycklar, utfärdarbytespolicy och eventuellt nytt händelseschema. Ingen osignerad återställning får byggas.

### D08 — Kryptografisk profil och framtida postkvantväg

- **Alternativ:** (a) Ed25519, (b) P-256, (c) båda klassiska profiler, (d) framtida hybrid klassisk + ML-DSA, (e) postkvant på ScooterCoin.
- **Rekommendation:** (c) i första klassiska profilen med `ed25519` som standard och `ecdsa-secp256r1-sha256` som alternativ. Utvärdera (d) först som separat off-chain-version med oberoende granskning. Välj inte (e) i detta projekt; en postkvantväg på kedjan kräver ett separat konsensusbeslut i kedjans eget projekt.
- **Blockerar:** Långsiktig algoritmpolicy, HSM-/nyckellagringsval och framtida formatversion. Den rekommenderade v1-profilen behöver ingen konsensusändring.

**Tillägg 2026-12-09:** Alternativ (d) är byggt som den valfria hybridprofilen `ed25519-mldsa44-v1`, avstängd som standard. Profilen använder Ed25519 och ML-DSA-44 över samma versionsmärkta, profil-, nyckel- och syftesbundna indata. Båda signaturerna är obligatoriska vid hybridverifiering. Signeringsprofil och verifieringspolicy är separata inställningar, och aktivering utan separat betrodd ML-DSA-nyckel eller utan providerstöd stoppas utan klassisk nedgradering. De exakta binära layouterna, uppmätta storlekar, providerversioner och verifieringskommandon finns i `arkitektur.md` avsnitt 4.2.1.

Beslutet ändrar inte befintliga klassiska objekt eller bevis. Endast nya bevis som verkligen signeras i hybridläge får tilläggets skydd; äldre bevis blir inte kvantresistenta retroaktivt. Registerlagring, batchankring, PostgreSQL, Fabric och ScooterCoin är oförändrade. Fristående ML-DSA och alternativ (e) ingår inte. Det långsiktiga valet av algoritmpolicy, HSM-/nyckellagring och eventuella framtida profiler är fortfarande öppet enligt D08.

### D09 — Exportpaket, storleksgränser och externa original

- **Alternativ:** (a) en JSON-fil plus separat payload, (b) ZIP-container med manifest och payload, (c) inbäddad base64-payload.
- **Rekommendation:** (a) som standard, med strikta gränser för JSON-storlek, historiklängd, claims-djup och antal kvitton. Lägg till (b) först när flera filer behöver signeras som en transportenhet. Undvik (c) för stora original.
- **Blockerar:** Slutlig export-API i P07, CLI-indata i P06 och demonstrationsnedladdning i P10. Exakta numeriska gränser ska fastställas i formatprofilen och testas.

## 3. Tjänst, SQL och registerdrift

### D10 — API-autentisering, tenants och behörigheter

- **Alternativ:** (a) lokal syntetisk utvecklaridentitet, (b) OIDC med roller per installation, (c) flerpartens externa identitetsleverantörer och tenantisolering.
- **Rekommendation:** (a) endast för lokal P07/P10 och (b) före delad drift. Låt innehavar- och utfärdarsignaturer vara kryptografiska behörigheter även när API:t har OIDC; en inloggning får inte ersätta objektsignaturen.
- **Blockerar:** Icke-lokal tjänstedrift, administrations-API, tenantmodell och säkerhetsacceptans. Blockerar inte syntetiska lokala tester.

### D11 — Fabric-chaincode: språk, SDK och pinnade versioner

- **Alternativ:** (a) Go Contract API, (b) annat officiellt stödd Fabric-chaincodespråk, (c) egen minimal chaincodetolk.
- **Rekommendation:** (a) Go Contract API i `chaincode/fabric`, C# i applikationsadaptern och exakt pinnade lokala Fabric-/SDK-versioner i P08. Välj inte (c). Versionerna ska dokumenteras från den faktiska lokala testmiljön.
- **Blockerar:** P08:s chaincodeprojekt, chaincode-pakethash och reproducerbar byggmiljö.

### D12 — Fabric-medlemskap, endorsement och private data

- **Alternativ:** (a) en org för utveckling, (b) två eller flera orgs med båda/alla i endorsement, (c) majoritet/threshold och separata regler för chaincodeuppgradering; claims på kanal eller i private-data-collection.
- **Rekommendation:** Minst två syntetiska organisationer och båda i endorsement för P08. Produktionspolicyn ska utgå från verkliga oberoende parter och ha en starkare separat policy för chaincodeuppgradering. Använd hash/off-chain-data som standard; private-data-collection kräver eget integritets- och backupunderlag.
- **Blockerar:** Verklig Fabric-styrning, P08:s slutliga nätverksprofil, dataskydd och tolkningen av bevisgarantin.

### D13 — Fabric-kvittots oberoende offlinekontroll

- **Alternativ:** (a) lita endast på applikationens signerade kvitto, (b) kontrollera tx/block/validering och MSP-attester, (c) distribuera komplett blockhistorik.
- **Rekommendation:** (b). Kvittot ska binda kanal/genesis, chaincode-version/pakethash, txid, blocknummer/hash, valideringskod och endorseringsorganisationer till historiska MSP-ankare. Alternativ (a) räcker inte som oberoende Fabric-bevis; (c) är onödigt tungt som standard.
- **Blockerar:** Exakt `details`-schema för Fabric, P06/P08-verifiering och tillitsarkivets MSP-format.

### D14 — PostgreSQL-finalitet, kvittosignering och hög tillgänglighet

- **Alternativ:** (a) final vid lokal commit, (b) final efter synkron replik, (c) final efter separat kvittosignerings-/WAL-arkiveringsbekräftelse; kvittosignering i applikation, separat signeringsprocess eller HSM.
- **Rekommendation:** V1 definierar (a) och redovisar replikering separat. Använd en separat registerkvittosnyckel utanför databasen i allvarligare drift. Kräv (b) eller (c) endast efter uppmätt RPO-behov; ändra inte ordet `final` utan att dokumentera den nya garantin i protokolldetaljerna.
- **Blockerar:** Produktions-HA, nyckelförvaring, RPO och restoreacceptans. Den lokala P05 använder (a).

### D15 — MySQL- och SQL Server-kvalificering

- **Alternativ:** (a) bygg båda direkt, (b) kvalificera vid konkret behov, (c) stöd endast PostgreSQL.
- **Rekommendation:** (b). Samma konformanssvit och acceptansfall ska användas, men varje motor får egna migrationer, låsnings-/isolationstester, felmappning och restoreprov. Inget stöd marknadsförs före grön motorspecifik integration.
- **Blockerar:** Endast respektive framtida databasadapter; inte PostgreSQL-spåret eller kärnan.

### D16 — Registerflytt och objektets livscykel mellan register

- **Alternativ:** (a) förbjud registerflytt i v1, (b) terminal avslut i gammalt register och nytt länkat objekt i nytt register, (c) automatisk brygga/dubbelauktoritet.
- **Rekommendation:** (a) i v1. Om flytt behövs, välj (b) med signerad avsluts-/ursprungslänk och två entydiga objekt-ID:n. Alternativ (c) avvisas eftersom det bryter regeln om exakt ett auktoritativt register.
- **Blockerar:** Framtida migrering mellan SQL/Fabric/ScooterCoin; inte utfärdande eller export inom ett register.

### D17 — Kompletterande ankare och intervall

- **Alternativ:** (a) inga ankare, (b) ankare vid varje huvud, (c) periodiskt Merkle-/batchankare av många huvuden.
- **Rekommendation:** Börja med (a) i kärnan och utvärdera (c) om upptäckt av SQL-operatörsförändringar behövs. Ett ankare är alltid `role: "anchor"` när SQL/Fabric är auktoritet och ändrar inte ägare eller finalitet.
- **Blockerar:** Eventuell P09-ankarintegration för SQL/Fabric, volym/avgiftsmodell och offlineformat för batchbevis. Ingen huvudnätsanvändning är godkänd.

## 4. ScooterCoin-beslut

### D18 — Endast hashkvitto eller även klientvaliderad objektutgång

- **Alternativ:** (a) endast `vdo-scootercoin-anchor-v1`, (b) endast `vdo-scootercoin-transfer-v1`, (c) båda som separata lägen.
- **Rekommendation:** Utvärdera (c) i simulator men håll implementation och garantier åtskilda. Rekommendera endast (a) som eventuellt första komplement till SQL/Fabric. Klientvaliderad transfer ska inte bli produktionsauktoritet utan separata säkerhets-, plånboks-, konflikt-, reorg- och återställningsbeslut.
- **Blockerar:** P09:s slutliga omfattning, objektets val av `register.track` och alla framtida påståenden om kedjebaserat ägande.

### D19 — Bekräftelsedjup, reorg och återinlämning

- **Alternativ:** (a) fast konfigurerat djup, (b) riskbaserat djup per objekt, (c) ingen transfer före manuellt godkänt djup; efter reorg antingen omindexera, återanvända signerad händelse eller kräva ny signatur.
- **Rekommendation:** Parameterisera (a) i simulatorn och testa uttryckligen lågt/högt djup. Inget produktionsvärde rekommenderas utan separat hot- och driftbedömning. Efter reorg ska kvittot bli `reorged`, export stoppas och återinlämning endast ske med samma idempotens-/UTXO-semantik efter automatisk konfliktkontroll; aldrig automatisk tillgångsflytt.
- **Blockerar:** Definition av ScooterCoin-`final`, P09:s reorglogik och varje framtida livebeslut.

### D20 — Objektutgångens script, avgifter och plånboksseparation

- **Alternativ:** (a) dedikerad markerad UTXO med minimalt syntetiskt värde, (b) endast OP_RETURN utan ägandeutgång, (c) specialscript/multisig; plånbok antingen delad eller helt separat.
- **Rekommendation:** Testa (a) endast i simulator för klientvaliderad transfer och (b) för hashkvitto. Specialscript (c) kräver ny granskning av plånbok, backup och stakingpåverkan. Använd alltid helt separata syntetiska nycklar/datakataloger och aldrig staking- eller explorerplånbok. Inga riktiga avgifter eller medel ingår i denna plan.
- **Blockerar:** P09:s konkreta objektutgång, återställning av scripts/descriptors, eventuella framtida avgifter och användartext om värde.

### D21 — Eventuell framtida huvudnätsprövning

- **Alternativ:** (a) avstå, (b) fortsätta endast simulator, (c) separat liten frivillig huvudnätsprövning efter godkända grindar, (d) skarp lansering på huvudnät.
- **Rekommendation:** (b) nu. Alternativ (c) kräver ett nytt uttryckligt beslut efter replay, backup, restore, reorg, oberoende granskning, nyckel-/avgiftspolicy och dokumenterad återställning. Alternativ (d) ingår inte och får inte härledas från arkitekturen.
- **Blockerar:** Alla skarpa transaktioner, publik testkedja, huvudnätslansering och kontakt med explorer/börs/staking. Inget sådant har gjorts.

## 5. Drift- och bevisbeslut som gäller alla spår

### D22 — Backupomfattning, retention och återställningsmål

- **Alternativ:** (a) endast registerdata, (b) register plus konfiguration/tillitsdata, (c) komplett disaster recovery med separat krypterad nyckelbackup; olika retention och RPO/RTO.
- **Rekommendation:** (c) för verklig drift, med register + konfiguration + publika tillitsdata i samma återställningsprov och privata nycklar i separat krypterad process. Fastställ RPO/RTO och retention ur verksamhetsbehov. Testa alltid restore till tom miljö och dubbel replay.
- **Blockerar:** Produktionsdrift, P11:s slutliga driftacceptans och avvecklingsplan. Syntetiska P05/P08/P09-prov kan använda kortlivade testbackupar.

### D23 — Oberoende verifieringsimplementation

- **Alternativ:** (a) endast C#-verifieraren, (b) en andra oberoende implementation i Python eller annat språk, (c) extern granskning av format och vektorer utan andra implementation.
- **Rekommendation:** Börja med (a) och gemensamma guldvektorer. Lägg till (c) före bredare användning och (b) när interoperabilitet är ett mätbart behov. Python får inte bli en dold andra kärna med egna formatregler.
- **Blockerar:** Oberoende interoperabilitetsgaranti och eventuell extern granskning; inte den första lokala P06-leveransen.

### D24 — Loggning, bevisbevarande och dataskydd

- **Alternativ:** (a) logga endast objekt-ID/hash, (b) logga hela claims och bevis, (c) konfigurerbar men standardmässigt minimerad loggning; bevara exporterade bevis hos ägare eller i tjänstarkiv.
- **Rekommendation:** (c) med (a) som standard. Logga aldrig privata nycklar eller original. Låt objektägaren behålla exporten och dokumentera om tjänsten också arkiverar den. Registerhistorikens oföränderlighet får inte användas för att lagra uppgifter som behöver raderas.
- **Blockerar:** Verkliga claims, driftloggning, arkivpolicy och dataskyddsgranskning före produktion.

## 6. Rekommenderad beslutsordning

1. **För att frysa formaten:** D02–D09, med syntetiska `demo-certificate-v1` som första schema.
2. **För lokal PostgreSQL-plattform:** D10 och D14 kan skjutas till före delad drift; P01–P07/P10 följer rekommendationerna lokalt.
3. **För Fabric:** D11–D13 före P08:s slutliga acceptans.
4. **För ScooterCoin-simulatorn:** D18–D20 före P09:s slutliga acceptans. D17 avgör om ankare också integreras med SQL/Fabric.
5. **För produktion eller avveckling:** D16 och D21–D24. D21 kräver alltid ett nytt uttryckligt beslut för huvudnät.

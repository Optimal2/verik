---
title: "Verik i korthet: vad det är, vad det möjliggör och hur säkert det är"
date: 2026-12-09
status: "Översikt för läsare utan förkunskaper. Arkitekturen i arkitektur.md är normerande."
---

# Verik i korthet

Verik är en plattform för digitala intyg som går att kontrollera i efterhand. Den här sidan
förklarar vad plattformen gör, vad kopplingen till ScooterCoin tillför och vad som är bevisat
respektive oprövat. Den kräver inga förkunskaper om blockkedjor.

Läget gäller 2026-12-09. Allt som beskrivs är mätt med påhittade testdata på lokala testnät.
Inget är kört mot ScooterCoins riktiga nät.

## Problemet Verik löser

Ett vanligt digitalt intyg, till exempel en pdf, går att kopiera och ändra utan att det syns.
Den som tar emot intyget måste lita på avsändaren eller ringa och fråga utfärdaren.

Verik gör tre saker åt det:

1. **Utfärdaren signerar intyget.** Varje ändring efteråt gör signaturen ogiltig.
2. **Varje händelse läggs till i en kedja.** Utfärdande, överlåtelse och återkallelse är egna
   signerade händelser. Varje händelse pekar på den föregående, så ingen kan ta bort eller byta
   plats på en händelse utan att det märks.
3. **Ett register avgör vad som gäller.** Registret vägrar till exempel två överlåtelser av samma
   intyg till olika mottagare.

Resultatet går att exportera som en bevisfil. Mottagaren kontrollerar filen på sin egen dator med
programmet `vdo verify`, utan nät och utan att fråga någon.

## Tre sorters register

Samma kärna fungerar med tre olika register. Man väljer ett per intyg när det utfärdas.

| Register | Passar när | Vem man litar på |
|---|---|---|
| PostgreSQL | En organisation äger och driver registret | Den organisationen |
| Hyperledger Fabric | Flera kända organisationer delar på registret | Organisationerna tillsammans |
| ScooterCoin | Man vill ha en oberoende tidsstämpel i en öppen kedja | Kedjans nätverk |

PostgreSQL är huvudspåret. ScooterCoin är ett tillval som man slår på uttryckligen.

## Vad ScooterCoin tillför

### Fingeravtrycket

Varje händelse i Verik har ett fingeravtryck: en kort teckenföljd som räknas fram ur innehållet.
Ändras ett enda tecken i händelsen blir fingeravtrycket ett helt annat. Fingeravtrycket avslöjar
ingenting om innehållet.

### Ankringen

Verik skriver fingeravtrycket i en ScooterCoin-transaktion. Det kallas att ankra. En liknelse:
man sätter in en annons med fingeravtrycket i en dagstidning. Tidningen är tryckt och spridd, så
ingen kan i efterhand påstå att fingeravtrycket såg annorlunda ut den dagen. Blockkedjan fyller
tidningens roll, med skillnaden att ingen enskild ägare kan trycka om upplagan.

Kvittot som Verik sparar innehåller hela beviskedjan: transaktionen, blocket den hamnade i och
uträkningen som knyter ihop dem. Den som kontrollerar kvittot räknar om allt själv och behöver
inte lita på Veriks eller nodens svar.

### Ankring av SQL-registret

Den vanligaste kombinationen är PostgreSQL som register och ScooterCoin som ankare. Verik samlar
då en grupp nya händelser, räknar fram ett gemensamt fingeravtryck för hela gruppen och ankrar det
i en enda transaktion. Det ger låg kostnad per händelse.

PostgreSQL bestämmer fortfarande vad som gäller. Ankaret ger en yttre referenspunkt: om någon
senare skriver om databasen stämmer den inte längre med det som står i kedjan.

## Vad ett ankare bevisar och inte bevisar

| Bevisar | Bevisar inte |
|---|---|
| Att just den här händelsen fanns när blocket skapades | Att uppgifterna i intyget är sanna |
| Att händelsen inte har ändrats sedan dess | Vem som äger intyget i dag |
| Att den ingick i ett visst block i kedjan | Att intyget inte har återkallats efter exporten |

En bevisfil som godkänns får resultatet `VALID_AS_EXPORTED`. Det betyder att historiken var giltig
när filen exporterades. Vill man veta vad som gäller just nu måste man fråga registret.

## Hur säkert och stabilt är det?

### Det som är mätt

- **Hela flödet mot en riktig nod.** Kontrollen `scripts/regtest-check.ps1` gick igenom alla elva
  steg 2026-12-08 mot en riktig, isolerad ScooterCoin-nod: ankring, väntan på bekräftelser, export,
  kontroll utan nät i två oberoende program (C# och Python) och hantering av en omkastad kedja.
- **Tre noder och omkastning.** Ett prov med tre noder på samma dator visade att transaktioner och
  block sprids mellan noderna och att Verik upptäcker när ett block överges.
- **Fientlig indata.** Kontrollprogrammet avvisar ändrade, stympade och överstora bevisfiler med
  stabila felkoder. Varje försvar i hotmodellen pekar på det test som bevisar det.
- **Kontrollen fann riktiga fel.** Provet mot en riktig nod avslöjade tre fel som testerna mot en
  simulerad nod hade dolt. Alla tre är rättade och täckta av tester.

### Det som inte är mätt

- **Det riktiga nätet.** Allt är kört på ett lokalt testnät där blocken skapas på beställning.
  Huvudnätet är avstängt i all levererad konfiguration och kräver två uttryckliga inställningar.
- **Flera datorer.** Noderna i trenodsprovet låg på samma maskin.
- **Proof-of-stake.** ScooterCoins sätt att skapa block på det riktiga nätet är inte prövat.
- **Kostnad och väntetid i verklig drift.** Avgifter och tid till bekräftelse är inte mätta utanför
  testnätet.

### Gränser att känna till

- **Slutgiltighet är en sannolikhet.** Ett ankare räknas som slutligt efter ett inställt antal
  bekräftelser. Ju fler block som byggts ovanpå, desto dyrare är det att kasta om kedjan, men det
  blir aldrig omöjligt. Kedjans säkerhet beror på hur många som deltar i nätverket.
- **Överlåtelser direkt i kedjan är avstängda.** Mot en riktig nod stöds bara ankring. Att låta
  kedjan själv avgöra ägandet fungerar i dag bara i simulatorn.
- **Nyckelhantering för drift saknas.** Säker lagring av nycklar i hårdvara, säker spridning av
  betrodda nycklar och automatiskt nyckelbyte ingår inte.
- **En databasadministratör kan fortfarande fuska.** Den som kontrollerar både databasen och
  signeringsnyckeln kan skriva om registret. Ankaret gör att det går att upptäcka, inte att det
  förhindras.
- **Nodversion.** Verik stöder ScooterCoin Core i 0.20-serien. Version 0.18.1 har ett annat
  blockformat och stöds inte.

### Sammanfattad bedömning

Tekniken fungerar och är kontrollerad från början till slut i testmiljö. Den är inte prövad i
verklig drift. Nästa steg mot drift är prov på flera maskiner, mätning på det riktiga nätets
villkor och en lösning för nyckelhantering.

## Prova själv

Demopaketet kör hela flödet på en vanlig dator, utan installation och utan nät:
[demonstration](drift/demonstration.md).

## Läs vidare

| Vill veta | Dokument |
|---|---|
| Hur ankringen går till steg för steg | [ScooterCoin anchoring](en/scootercoin.md) |
| Hur SQL-händelser ankras i grupp | [SQL anchoring](en/sql-anchoring.md) |
| Vilka hot som är bemötta och vilka som inte är det | [Threat model](en/threat-model.md) |
| Hur kontrollen mot en riktig nod körs | [Regtest runbook](en/regtest-runbook.md) |
| Vad varje register bevisar, i detalj | [English overview](en/overview.md) |
| Den fullständiga specifikationen | [Arkitektur](arkitektur.md) |
| Vilka beslut som återstår | [Beslut som återstår](beslut-som-aterstar.md) |

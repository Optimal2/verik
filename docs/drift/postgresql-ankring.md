---
title: "PostgreSQL-batchankring i ScooterCoin"
date: 2026-12-08
status: "Lokal implementation med PostgreSQL och processintern simulator"
---

# PostgreSQL-batchankring i ScooterCoin

## Vad som fanns före P16

PostgreSQL och ScooterCoin var två separata `IRegister`-adaptar. `ScooterCoinAnchor` kunde fästa ett annat
registers aktuella huvudhash, men det fanns ingen komponent som läste SQL:ts globala händelseserie, sparade
ankarbatchar, återupptog en kraschad sändning eller exporterade inclusionsbevis per händelse. En SQL-export
innehöll därför normalt bara det auktoritativa SQL-kvittot för huvudet.

P16 behåller PostgreSQL som system of record. ScooterCoin blir ett kompletterande bevislager, aldrig en andra
auktoritet för ägande, ordning eller vinnande transfer.

## Batch och on-chain-format

1. Ankarkomponenten läser ännu inte ankade händelser i stigande `register_sequence`, högst konfigurerad
   batchstorlek. En pågående batch får sin fasta händelsemängd; samtidiga nya skrivningar hamnar i nästa batch.
2. Händelsernas 32-byte `event_hash` kombineras i registerordning med dubbel-SHA-256. Udda sista nod dupliceras.
3. Roten fästs i **en** transaktion med det oförändrade formatet `vdo-scootercoin-anchor-v1`: ASCII-prefix,
   nollbyte och rotens 32 råa byte i exakt en `OP_RETURN`-output.
4. Samma txid måste uppnå konfigurerat bekräftelsedjup innan batchen är `final`. En transaktion per batch är
   hela kedjekostnadsmodellen; antalet händelser ändrar inte antalet ankare. Tjänstens simulator har ingen annan
   blockproducent och bryter därför ett block per avläsning av ett bekräftat ankare tills djupet är nått.

Batch-id, första/sista registerposition, ordnade händelsehashar, rot, råtransaktion, txid, finansierings-outpoint,
tillstånd, blockhash/höjd/djup, tipp och blockets Merkle-uppgifter lagras i PostgreSQL. Nya migrationen
`003_scootercoin_anchoring.sql` är forward-only och tillämpas en gång av den checksummade migrationsköraren.
Batchintervall, rot och sparad transaktion är oföränderliga. En händelse kan tillhöra högst en batch.

## Krasch-, reorg- och dropphantering

Komponenten serialiseras med ett databaslås och har bara en aktiv batch per installation. Råtransaktionen och
txid sparas atomiskt före första sändning. Efter omstart gäller:

- `planned` utan tidigare sändning: slå först upp txid. Skicka endast de sparade bytesen om kedjan inte känner
  till dem. En krasch efter att noden tagit emot transaktionen skapar därför ingen ersättare.
- `broadcast`/`pending`: läs samma txid igen och lagra ny observation. Nya händelser väntar.
- `final`: omprövas vid senare körning. Om aktivt djup går förlorat blir batchen `reorged` och felet `reorged`
  returneras enligt den befintliga regeln. Nästa körning kan återinsätta **samma** transaktion och gå via
  `pending` till `final` med nytt blockbevis.
- Okänd/borttagen tidigare skickad transaktion blir `dropped` och ger `transaction_dropped`. Nästa körning
  åter sänder samma råa transaktion. En konflikt eller ogiltig input ger `register_unavailable`; komponenten
  bygger aldrig en ny transaktion för samma intervall och gissar inte ett utfall.

Ett gammalt exporterat bevis ändras inte av en senare reorg. Det beskriver sin observation vid exporttiden.

## Proof-export och offlinegräns

`vdo-proof-v1` och dess JSON-schema är oförändrade. Formatets befintliga `receipts`-samling får redan innehålla
kompletterande ankare. För varje händelse i en final batch kan exporten lägga till ett signerat kvitto med den
nya protokollversionen `vdo-postgresql-scootercoin-anchor-v1`. Kvittot innehåller:

- objekt, händelsessekvens och händelsehash,
- batch-id, registerintervall, händelsens index och gren till batchroten,
- rå transaktion, txid och outputindex,
- blockheader, blockhash/höjd samt transaktionens Merkle-gren och index,
- observerat och krävt bekräftelsedjup vid exporten.

Offlineverifieraren kontrollerar händelse → batchrot, exakt on-chain-commitment, txid → blockheader, headerhash,
kvittohashar, signaturer och tillitsarkiv utan databas eller kedjeåtkomst. Resultatet bevisar att batchroten fanns
i den deklarerade blockheadern vid exporttiden. Det bevisar **inte** aktuell bästa kedja, permanent finalitet,
nuvarande ägande eller affärsanspråkens sanningshalt. SQL:ts auktoritativa kvitto måste finnas separat.

Ett bevis har högst 256 kvitton. Om historiken är för stor för alla ankare utelämnas äldre valfria ankare och de
högsta händelsesekvenserna prioriteras; det auktoritativa huvudkvittot tas aldrig bort.

Befintliga bevis och guldvektorer är byteidentiska. Nya vektorer ligger i
`test-vectors/offline/postgresql-anchored/` med separat syntetiskt tillitsarkiv.

## Tjänstkonfiguration

Ankring är avstängt som standard. Minsta lokala simulatorval är:

```text
Register:Adapter=postgresql
Register:PostgreSql:Anchoring:Enabled=true
Register:PostgreSql:Anchoring:Backend=simulator
Register:PostgreSql:Anchoring:PrivateKeyPath=<lokal-syntetisk-ankarnyckel>
```

Ankarnyckeln är separat från SQL-registrets nyckel och måste ha rollen `register` för `scootercoin-simnet` i
tillitsarkivet. `--dev-keys` skapar `anchor.private.json` och rätt syntetisk tillitspost endast när ankring är
aktiverat. Lägg inga privata nycklar eller lösenord i repot.

`Backend=rpc` kräver uttrycklig konfiguration av hela den befintliga `Register:ScooterCoinRpc`-profilen. Det finns
ingen endpoint-, huvudnäts- eller automatisk simulatorfallback. Migration är fortfarande en separat
administratörsåtgärd; tjänsten migrerar inte databasen tyst.

Se nycklarna och standardvärdena i [tjänstekonfiguration](tjanstekonfiguration.md).

## Kostnad och gränser

- En batch innehåller 1–10 000 händelser; standard är 1 000. Större batchar minskar antalet transaktioner men
  ökar exportens gren- och kvittodata.
- En aktiv batch åt gången begränsar finansieringskonflikter och förenklar återställning. Det är ett
  genomströmningsavtag, inte en kedjebegränsning.
- Simulatorn har ingen beständig plånbok eller konsensus och bevisar inte en verklig nods policy. RPC-vägen är
  inte livemättad i detta paket.
- En illvillig databasadministratör kan fortfarande ersätta databas och SQL-nyckel. Ankring ger en extern
  hashbindning för upptäckt mot tidigare betrodda rötter, men hindrar inte en sådan ersättning.

## Verifiering

```powershell
pwsh -NoProfile -File scripts/local-ci.ps1 -Snabb -MedPostgres -MedScooterCoinSim
```

Testerna använder ett tillfälligt loopbackkluster, syntetiska nycklar och den processinterna simulatorn. De täcker
1/2/3/udda/stora Merkle-batchar, finalitet, krasch runt sändning, reorg, drop och åter sändning, samtidiga
skrivningar, HTTP-export samt manipulerad gren/rot/txid i den riktiga offlineverifieraren.

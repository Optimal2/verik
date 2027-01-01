# ScooterCoin-simulator

Detta är en deterministisk UTXO- och blockkedjesimulator i samma process som testet. Den är en fristående del av det framtida P09-arbetet och gör det möjligt att prova hashankare, klientvaliderade objektutgångar, dubbelspend, bekräftelsedjup, omorganisation och återställning utan någon kedjenod.

Biblioteket `ScooterCoinSim` använder endast .NET:s standardbibliotek. Kedje-id:t måste vara exakt `scootercoin-simnet`. Alla nyckelnamn börjar med `simkey:` och alla värden är syntetiska.

## Vad simulatorn avsiktligt inte är

Simulatorn är inte en ScooterCoin-nod, plånbok, konsensusimplementation eller verifiering av riktiga betalningar. Den har ingen nätverkskod, ingen väggklocka, inga trådar och ingen automatisk filåtkomst. Den kontaktar aldrig huvudnät, publika testnät, explorers, börser eller stakingtjänster.

Den saknar staking, avgiftsmarknad, signaturverifiering, plånbokskryptering, riktiga adresser och allmänna scripts. `simkey:` är en etikett för ett syntetiskt test, inte en adress. En giltig simulerad transaktion bevisar därför inte att en privat nyckel har godkänt spenden. Modellens övriga förenklingar beskrivs i `docs/drift/scootercoin-simulering.md`.

## Testa

Kör från repots rot:

```text
dotnet test deploy/local/scootercoin-sim/tests/ScooterCoinSim.Tests/ScooterCoinSim.Tests.csproj --configuration Release
```

Testprojektet använder xUnit. Katalogens egna `Directory.Build.props` och `Directory.Packages.props` gör att bygget inte är beroende av motsvarande filer i repots rot. Testerna omfattar UTXO och OP_RETURN, Merkle-grenar för 1, 2, 3 och 7 transaktioner, sabotage, dubbelspend, deterministisk blockproduktion, reorg, bekräftelsedjup, två snapshot-återställningar och en genomsökning som förbjuder nätverks-API:er i simulatorkällorna.

## Kort användning

```csharp
using ScooterCoinSim;

var chain = new SimulatedChain("scootercoin-simnet");
UnspentOutput genesis = chain.GetUnspentOutputs().Single();
var anchor = new Transaction(
    [new TransactionInput(genesis.OutPoint)],
    [
        TransactionOutput.PayToSyntheticKey(genesis.Output.Value, "simkey:alice"),
        TransactionOutput.CreateDataCarrier(new byte[32])
    ]);

chain.SubmitTransaction(anchor);
BlockProductionResult produced = chain.ProduceBlock(time: 100);
IReadOnlyList<string> branch = produced.Block.GetMerkleBranch(anchor.TxId);
bool included = MerkleTree.Verify(anchor.TxId, branch, 0, produced.Block.Header.MerkleRoot);
```

`ProduceBlockOn` bygger en uttrycklig gren från ett känt block. En konkurrerande gren blir aktiv först när den är strikt längre. `GetTransactionObservation` visar då `Reorged` och djup noll för en transaktion som bara finns på den förlorande grenen. `ReorganizeTip` kan dessutom återlägga bortkopplade transaktioner i mempoolen och välja att bryta dem i ett nytt block. `DropTransaction` provar en transaktion som inte kommer tillbaka. `CreateSnapshot` returnerar kanoniska bytes som kan återställas med `SimulatedChain.Restore`; biblioteket skriver inte bytes till fil själv.

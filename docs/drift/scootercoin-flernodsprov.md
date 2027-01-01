# ScooterCoin: flernodsprov i regtest

Uppmätt 2026-12-08 med tre noder av `Scootercoin Core v0.20.1` i regtest
på samma maskin. Nod A lyssnar, nod B och C ansluter till A. Bara
syntetiska transaktioner. Inget huvudnät har använts.

## Det som fungerar

| Prov | Utfall |
|---|---|
| Blocksynk mellan tre noder | Samma höjd och samma bästa block på alla tre. |
| Transaktion sänd via A | Fanns i mempoolen på B och C inom tre sekunder. |
| Block brutet på B | A och C följde efter. |
| `gettxoutproof` och `verifytxoutproof` | Beviset gick att hämta och verifiera på alla tre noderna, även på de noder som varken sände transaktionen eller bröt blocket. Kräver `txindex=1`. |
| Tjänstens livetest | `Regtest_anchor_reaches_depth_and_verifies_offline` godkänt mot nod A efter rättningen av blockhuvudets tolkning. |

## Omorganisering

Nod C isolerades med `setnetworkactive false`. En transaktion sändes via A
och fick en bekräftelse i ett block på A. C bröt under tiden tre egna
block och anslöts sedan igen.

| Mätpunkt | Före | Efter |
|---|---|---|
| Höjd A, B / C | 116 / 118 | 118 / 118, samma bästa block |
| Transaktionens bekräftelser på A | 1 | 0 |
| Transaktionen i A:s mempool | nej | ja |
| A:s gamla block | i huvudkedjan | `confirmations = -1` |
| `verifytxoutproof` på det gamla beviset | godkänt | `Block not found in chain` |
| Bevis för en transaktion före delningen | godkänt | godkänt |

Slutsatser för adaptern:

- En bekräftelse är inget kvitto. Ett ankare är slutgiltigt först vid
  det konfigurerade djupet. Livetestet väntar redan in det djupet.
- En transaktion som faller ur kedjan försvinner inte. Den går tillbaka
  till mempoolen och kommer med i ett senare block. Kvittot ska då
  byggas om mot det nya blocket.
- Ett offlinebevis mot ett övergivet block avvisas av noden. Ett bevis
  som ligger djupare än omorganiseringen påverkas inte.

## Hanteras av P09d

P09d återger beteendet deterministiskt i simulatorn: bortkopplade transaktioner kan återläggas i mempoolen och brytas i ett nytt block. Adaptern rensar gamla block- och Merkle-referenser, bygger kvittot mot det nya blocket vid uppnått djup och har stabila fel för borttagen transaktion respektive omprövning av ett tidigare slutligt kvitto. Offlinekontrollen kan dessutom kräva att kvittots block finns i en ny, komplett aktiv headerkedja. Detta är tester av adapterlogiken, inte en ny mätning mot en verklig nod.

## Hanteras av P09e

RPC-klienten har en ordnad nodlista, begränsad failover för läsning och sändning samt kvorumskontroll av blockhashen
på ankarhöjden innan `final`. Tvister och otillräckligt kvorum blir `pending` med stabil diagnostik. Testerna använder
enbart processinterna falska HTTP-handlers och syntetiska kedjor. Detta är klientlogik, **inte en ny mätning mot de tre
verkliga noderna**. Tjänstens aktivering tillkommer först i P09f.

## Hanteras av P09f

P09f gör RPC till ett explicit `Register:ScooterCoin:Backend=rpc`-val i `Vdo.Service`; simulatorn är fortfarande
standard. Tjänsten binder nodlistan, plånböcker, avgiftstak, bekräftelsedjup och kvorum, validerar kedja/genesis/
plånbok vid start och visar alias-säker höjd, lag och överensstämmelse i `/health`. HTTP-flöde, failover, tvist,
startfel och registerkonformans är provade med processinterna falska handlers. Ett separat `KraverScooterCoinNod`-
livetest finns men har inte körts. Detta är alltså **inte en ny mätning mot de tre verkliga noderna**.

## Inte provat

- PoS-block. Alla block i provet är PoW-block från `generatetoaddress`.
  PoS-block har ett blockhuvud med variabel längd.
- Noder på olika maskiner och nätavbrott under pågående förankring.
- P09e:s och P09f:s failover och kvorum mot verkliga noder samtidigt; detta kräver ett separat mätt prov.
- En omorganisering som är djupare än tjänstens bekräftelsedjup.

## Blockhuvudet

ScooterCoins blockhuvud är längre än Bitcoins: 80 standardbyte, därefter
`prevoutStake` (32 byte transaktions-id och 4 byte index) och en
längdprefixad blocksignatur. PoW-block i regtest blir 117 byte.
Blockhashen är dubbel SHA-256 av de första 80 byten.

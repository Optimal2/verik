# Documentation index

The English guides are under [`en/`](en/). The architecture specification, the protocol documents and the operating
guides are written in Swedish.

## English

| Document | Content |
|---|---|
| [Verik in brief](en/in-brief.md) | Plain-language overview, what has been measured and what has not |
| [Overview](en/overview.md) | Architecture and what each register proves |
| [Demo walkthrough](en/demo.md) | The local browser demo, step by step |
| [Tutorial](en/tutorial.md) | Command line and service API, end to end with synthetic keys |
| [API reference](en/api.md) | v1 routes, schemas, status codes and stable errors |
| [`vdo-proof-v1`](en/spec/vdo-proof-v1.md) | The normative export format |
| [Keys](en/keys.md) | Key rotation, compromise and historical verification |
| [Threat model](en/threat-model.md) | Threats, defences and the tests that cover them |
| [PostgreSQL](en/postgresql.md) | The SQL register and its load measurements |
| [SQL anchoring](en/sql-anchoring.md) | Batch anchoring of SQL events |
| [ScooterCoin anchoring](en/scootercoin.md) | The optional public-chain anchoring |
| [Regtest runbook](en/regtest-runbook.md) | Running the check against an isolated local node |
| [Performance](en/performance.md) | Benchmark method and results |

## Svenska

| Dokument | Innehåll |
|---|---|
| [Verik i korthet](oversikt.md) | Översikt utan förkunskaper |
| [Arkitektur](arkitektur.md) | Den normerande specifikationen |
| [Beslut som återstår](beslut-som-aterstar.md) | Öppna konstruktionsval, D01–D24 |
| [Protokoll](protokoll/) | Format, API, registerkontrakt samt nycklar och tillit |
| [Drift](drift/) | Lokal CI, demonstration, PostgreSQL, Fabric, ankring, nyckelrotation och återställning |

## Work package labels

Code comments, test names and documents use labels such as `P01`–`P16` and `P09d`. They name the work packages in
which the platform was first built (for example P01 core formats, P05 the PostgreSQL adapter, P09 the chain adapter,
P11 the combined acceptance gate). They are kept because test traits, file names and the identifier
`vdo-p11-audit-rules-v1` refer to them. They do not refer to any document outside this repository.

Beteckningar som `P01`–`P16` och `P09d` i kod, testnamn och dokument är arbetspaket från plattformens uppbyggnad.
De pekar inte på något dokument utanför repot.

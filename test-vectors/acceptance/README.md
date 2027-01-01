# Syntetiska acceptansfixturer

Alla filer i denna katalog är deterministiska testdata utan verkliga identiteter, nycklar, tillgångar eller kunduppgifter.
Nycklar för de levande acceptanstesterna genereras vid testtillfället och sparas aldrig här.

- `proof-v2.vdo-proof.json` är den befintliga syntetiska v1-offlinevektorn med endast toppnivåfältet `format` ändrat till `vdo-proof-v2`. Övriga v1-fält är orörda. Den ska alltid avvisas med `unsupported_version` av v1-verifieraren.
- `audit-rules.json` anger förbjudna standardportar och ett avgränsat mönster för resurser som inte får förekomma i testloggar eller effektiv testkonfiguration.
- `rows.json` är grindens namngivna koppling mellan acceptansrad och xUnit-test. `allow_skip` är sant endast för P08-rader, den dokumenterat saknade minneshooken och den avsiktligt uteslutna riktiga ScooterCoin-noden.

Återgenerera versionsfixturen från repots rot med PowerShell 7:

```powershell
$source = Get-Content -Raw -LiteralPath test-vectors/offline/active.vdo-proof.json
$target = $source.Replace('"format": "vdo-proof-v1"', '"format": "vdo-proof-v2"')
[System.IO.File]::WriteAllText(
    (Join-Path (Get-Location) 'test-vectors/acceptance/proof-v2.vdo-proof.json'),
    $target,
    [System.Text.UTF8Encoding]::new($false))
```

Kommandot ändrar inga hashar eller signaturer och ska användas endast om den underliggande syntetiska v1-vektorn avsiktligt bytts. Granska diffen; skapa aldrig en tyst ändring av en befintlig v1-vektor. `rows.json` och `audit-rules.json` underhålls manuellt tillsammans med testnamnen och granskas av `scripts/test-local.ps1`.

# Summa handoff

## Objective

Build Summa, the invoicing, receivables and ledger application, on F# and the
Echelon foundation stack, under Praxis.

## Current state

- See [`context/CURRENT-STATE.md`](context/CURRENT-STATE.md) and
  [`context/ARCHITECTURE.md`](context/ARCHITECTURE.md). Coverage is in
  [`docs/requirements/implementation-gap-analysis.md`](docs/requirements/implementation-gap-analysis.md):
  196 tested, 39 partial, 0 missing of 235.
- WI-0059 (2026-11-30): SUM0-050 requirement precedence as the pure F#
  `Summa.Ledger.Precedence` (`PrecedenceTests`, 9 tests). It reports a conflict
  and stops; it does not infer which constraints a requirement violates.
- WI-0058 (2026-11-30): property tests (`LedgerPropertyTests`,
  `ReceivablePropertyTests`), failure injection (`FailureInjectionTests`) and
  the v0.2 scenarios (`ScenarioTests`) in `tests/Summa.Storage.Tests`, using
  FsCheck. Fixes: `Ledger.validate` compares exact totals (`AmountOutOfRange`);
  `Credits.remaining` gives a reversed payment's credit nothing; `Invariants`
  refuses an invoice entry or receivable obligation without its invoice.
- Findings not changed: proposing an accepted proposal again is refused as
  `IdReused` (safe, not idempotent); master-data saves (rate card,
  engagement, customer) append an audit event even when nothing changed.

## Next action

WI-0031 remainder (export and escape hatch, SUM1-020, SUM0-001),
then WI-0029, WI-0044, WI-0051 and the live check WI-0036.

## Validation

```bash
npm ci
./praxis validate
dotnet test Summa.sln
```

## Unresolved questions

1. The live Fides deployment and Summa data repository (WI-0036) are not yet
   exercised end to end.

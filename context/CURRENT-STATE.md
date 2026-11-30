# Summa current state

Updated 2026-11-30 (WI-0058: property, failure-injection and scenario tests).

## Repository status

- Praxis 3.26.0, Ordo 1.20.0 and Visual Engineering 1.0.1 through Conditor at
  echelon-current 1.43.0 (`conditor.json`, WI-0057). Arca 0.7.1, Fides 0.2.0
  and Limen.Routing 0.9.0 are attested release assets in `vendor/nuget`
  (`NuGet.config` source mapping); Limen, Forma, Folio and Aegis 2.0.2 are
  required foundations (`.echelon/foundations.json`).
- Projects: `Summa.Ledger` (pure financial domain), `Summa.Storage` (records,
  commands, invariants and verification on Arca), `Summa.Operations` (backup,
  recovery, migrations), `Summa.Access` (principals and capabilities),
  `Summa.Contracts` (Chrona-to-Summa package), `Summa.Web.Engine` and
  `Summa.Web.Application` (Limen pages, Aegis boundary), `Summa.Wasm`.
- Financial data is authoritative in GitHub through Arca's GitHub provider:
  one record per file, one command per commit, optimistic concurrency, with
  the Fides token provider (WI-0020, WI-0037). The accounting app is deployed
  to GitHub Pages (WI-0039).

## Observed facts

- Coverage is tracked row by row in
  `docs/requirements/implementation-gap-analysis.md` (counts enforced by
  `tests/Summa.Tests/GapAnalysisTests.fs`): 195 tested, 39 partial, 1 missing
  of 235 (SUM0-050, still in WI-0031).
- `dotnet test Summa.sln`: 707 tests pass (Contracts 64, Summa 199, Storage
  191, Web 253). The Web suite needs `npm ci` first for the pinned
  `@echelon-foundry` packages.
- WI-0058 added FsCheck (tests only) with property tests of the accounting
  invariants (SUM3-042), failure injection at the Arca port (SUM3-043) and
  the twenty v0.2 scenarios (SUM2-032), all in `tests/Summa.Storage.Tests`.
  They found three defects, now fixed: 64-bit overflow let an unbalanced entry
  post; a reversed payment's credit could still be applied or refunded; and a
  half-written issue (an entry or obligation without its invoice) loaded clean.

## Active work

Open items: WI-0029 (operational safety remainder), WI-0031 (export and
escape hatch, SUM1-020, SUM0-001, SUM0-050), WI-0036 (live end-to-end check
against a real Fides deployment and data repository), WI-0044 (v0.4 UI
remainder) and WI-0051 (local books encrypted at rest).

## Largest decision-relevant unknown

The behaviour against the user's real Fides deployment and Summa data
repository (WI-0036): storage and sign-in are proven against Arca's
in-memory and fake GitHub providers and the conformance suites.

## Baseline

`main` at `0e825a6` (2026-10-07): 0 tested, 1 partial, 234 missing of 235
requirement rows.

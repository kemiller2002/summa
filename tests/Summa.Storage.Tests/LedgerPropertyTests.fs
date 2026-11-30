/// SUM3-042 property tests of the ledger and of invoice totals: for every
/// posted entry debits equal credits, the trial balance balances, posting
/// is idempotent, reversals restore balances, and every issued invoice adds
/// up and posts exactly its total.
module Summa.Storage.Tests.LedgerPropertyTests

open System
open Xunit
open FsCheck.FSharp
open Summa.Ledger.Money
open Summa.Ledger.Ledger
open Summa.Ledger.Invoicing
open Summa.Ledger.Payments
open Summa.Storage
open Summa.Storage.Tests.Books
open Summa.Storage.Tests.Generators

let private lastDay = DateOnly(2026, 12, 31)

/// Exact totals of debits and credits over every posted line.
let private ledgerTotals (ledger: Ledger) =
    ledger.Entries
    |> Map.toList
    |> List.collect (fun (_, e) -> e.Lines)
    |> List.fold
        (fun (d: bigint, c: bigint) l ->
            match l.Side with
            | Debit m -> d + bigint m.Minor, c
            | Credit m -> d, c + bigint m.Minor)
        (0I, 0I)

/// The trial balance: debit-normal balances equal credit-normal balances.
let private trialBalances (ledger: Ledger) =
    let sides =
        ledger.Accounts
        |> Map.toList
        |> List.map (fun (id, a) -> normalBalance a.Type, bigint (balance ledger "USD" lastDay id).Minor)

    let total side = sides |> List.filter (fst >> (=) side) |> List.sumBy snd
    total DebitNormal = total CreditNormal

let private assertSoundBooks (books: Books) =
    let ledger = books.Ledger
    let d, c = ledgerTotals ledger
    if d <> c then failwith $"the ledger's debits {d} and credits {c} differ"
    if not (trialBalances ledger) then failwith "the trial balance does not balance"

    match Invariants.check (start books) with
    | [] -> ()
    | violations -> failwith $"%A{violations}"

let private assertSound (ledger: Ledger) = assertSoundBooks (openBooks ledger)

let private postAll (drafts: EntryDraft list) =
    drafts
    |> List.indexed
    |> List.fold (fun ledger (i, d) -> post ledgerContext $"key-{i}" $"JE-{i}" d ledger |> ok |> fst) taxedChart

[<Fact>]
let ``every balanced entry posts, every posted entry balances and the trial balance balances`` () =
    check 300 (Arb.fromGen (Gen.listOf balancedDraft)) (fun drafts ->
        let ledger = postAll drafts
        Assert.Equal(drafts.Length, ledger.Journal.Length)
        assertSound ledger)

[<Fact>]
let ``an unbalanced entry is always refused and changes nothing, however large its amounts`` () =
    check 300 (Arb.fromGen unbalancedDraft) (fun draft ->
        match post ledgerContext "key-x" "JE-X" draft taxedChart with
        | Ok _ -> failwith $"an unbalanced entry posted: %A{draft.Lines}"
        | Error problems -> Assert.Contains(problems, fun p -> match p with Unbalanced _ | AmountOutOfRange -> true | _ -> false))

[<Fact>]
let ``posting again under the same key changes nothing`` () =
    check 200 (Arb.fromGen (Gen.nonEmptyListOf balancedDraft)) (fun drafts ->
        let ledger = postAll drafts
        let again = drafts |> List.indexed |> List.fold (fun l (i, d) -> post ledgerContext $"key-{i}" $"JE-other-{i}" d l |> ok |> fst) ledger
        Assert.True((ledger = again)))

[<Fact>]
let ``a reversal restores every balance, and an entry is reversed at most once`` () =
    check 200 (Arb.fromGen (Gen.zip (Gen.listOf balancedDraft) balancedDraft)) (fun (before, entry) ->
        let ledger = postAll before
        let posted = post ledgerContext "key-target" "JE-T" entry ledger |> ok |> fst
        let reversed = reverse ledgerContext "JE-T" "JE-T-R" (DateOnly(2026, 11, 1)) posted |> ok |> fst

        for KeyValue(id, _) in ledger.Accounts do
            Assert.Equal(balance ledger "USD" lastDay id, balance reversed "USD" lastDay id)

        assertSound reversed

        match reverse ledgerContext "JE-T" "JE-T-R2" (DateOnly(2026, 11, 2)) reversed with
        | Error [ AlreadyReversed "JE-T" ] -> ()
        | other -> failwith $"%A{other}")

[<Fact>]
let ``nothing posts into a closed or locked period`` () =
    check 100 (Arb.fromGen (Gen.zip balancedDraft (Gen.elements [ closePeriod; lockPeriod ]))) (fun (entry, shut) ->
        let ledger = shut ledgerContext (2026, 10) taxedChart

        match post ledgerContext "key-c" "JE-C" entry ledger with
        | Error problems -> Assert.Contains(PeriodNotOpen(2026, 10), problems)
        | Ok _ -> failwith "an entry posted into a closed period")

let private customers = openBooks taxedChart |> saveCustomer ledgerContext abc |> saveCustomer ledgerContext xyz

[<Fact>]
let ``every issued invoice adds up, posts exactly its total, and a refused one changes nothing`` () =
    check 300 (Arb.fromGen (invoiceDraft "D-P" abc.Id)) (fun generated ->
        let books = saveDraft ledgerContext generated customers |> ok
        let request = { issueAs "D-P" 1 (DateOnly(2026, 10, 7)) with ExpectedVersion = books.Drafts["D-P"].Version }

        match issue ledgerContext request books with
        // A draft that is not issuable (no positive total, a discount larger
        // than its line, a tax without a taxable line) is refused whole.
        | Error problems -> Assert.NotEmpty problems
        | Ok(issued, invoice) ->
            let net = invoice.Lines |> List.map lineAmount |> sum "USD"
            Assert.Equal(net, invoice.Subtotal)
            Assert.Equal(add (subtract net (discountTotal "USD" net invoice.Discounts)) (adjustmentTotal "USD" invoice.Adjustments), invoice.Total)
            Assert.True(isPositive invoice.Total)
            let entry = issued.Ledger.Entries[invoice.JournalEntryId]
            Assert.Equal(Debit invoice.Total, (entry.Lines |> List.find (fun l -> l.AccountId = "ar")).Side)
            Assert.Equal(invoice.Total, issued.Obligations[invoice.ObligationId].OriginalAmount)
            let r = start issued
            Assert.Equal(invoice.Total, outstanding r invoice)
            Assert.Equal(invoice.Total, balance issued.Ledger "USD" lastDay "ar")
            assertSoundBooks issued
            Assert.Empty(Invariants.check r)
            // Issuing the same draft again returns the same invoice and changes nothing.
            let again, same = issue ledgerContext request issued |> ok
            Assert.True((again = issued && same = invoice)))

[<Fact>]
let ``the invoice generator mostly makes issuable drafts, so the property above is not vacuous`` () =
    let issued =
        Gen.sample 400 (invoiceDraft "D-P" abc.Id)
        |> Array.filter (fun generated ->
            let books = saveDraft ledgerContext generated customers |> ok
            issue ledgerContext { issueAs "D-P" 1 (DateOnly(2026, 10, 7)) with ExpectedVersion = books.Drafts["D-P"].Version } books |> Result.isOk)

    Assert.True(issued.Length > 200, $"only {issued.Length} of 400 generated drafts issued")

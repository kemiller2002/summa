/// SUM2-032: the twenty v0.2 required scenarios. Each runs as steps on
/// books holding one issued invoice (INV-001, 6,050.00 USD, Net 30) and is
/// checked for its domain state, ledger balances, obligations and audit
/// trail; then every step is run again to prove it idempotent, and the
/// books must pass every accounting invariant (`ReceivablePropertyTests.sound`).
module Summa.Storage.Tests.ScenarioTests

open System
open Xunit
open Summa.Ledger.Money
open Summa.Ledger.Ledger
open Summa.Ledger.Invoicing
open Summa.Ledger.Payments
open Summa.Ledger.Credits
open Summa.Storage.Tests.Books
open Summa.Storage.Tests.Generators

type Step = Receivables -> Result<Receivables, string>

[<NoEquality; NoComparison>]
type Scenario =
    { Steps: Step list
      /// Audit events the steps must leave, in order among themselves.
      Audit: string list
      /// Cash moved outside receivables (expenses, opening balances).
      OtherCash: int64
      Check: Receivables -> unit }

let private lift (f: Receivables -> Result<Receivables, 'e>) : Step = fun r -> f r |> Result.mapError (sprintf "%A")
let private onBooks (f: Books -> Result<Books, 'e>) : Step = fun r -> f r.Books |> Result.map (fun b -> { r with Books = b }) |> Result.mapError (sprintf "%A")
let private onLedger (f: Ledger -> Result<Ledger, 'e>) : Step = onBooks (fun b -> f b.Ledger |> Result.map (fun l -> { b with Ledger = l }))

let private issued () =
    let books = openBooks taxedChart |> saveCustomer ledgerContext abc |> saveCustomer ledgerContext xyz |> saveDraft ledgerContext draft |> ok
    start (issue ledgerContext issueRequest books |> ok |> fst)

let private total = 605000L
let private bal (r: Receivables) (account: string) = (balance r.Books.Ledger "USD" (DateOnly(2027, 12, 31)) account).Minor
let private inv1 (r: Receivables) = r.Books.Invoices["INV-001"]

let private pay id amount (date: DateOnly) = lift (recordPayment ledgerContext { payment with Id = id; Amount = usd amount; DateReceived = date; Reference = $"REF-{id}" })
let private alloc id paymentId invoiceId amount = lift (allocate ledgerContext { allocation with AllocationId = id; PaymentId = paymentId; InvoiceId = invoiceId; Amount = usd amount; JournalEntryId = $"JE-{id}" })
let private oct day = DateOnly(2026, 10, day)

let private expectStatus expected owed (r: Receivables) =
    Assert.Equal(expected, status r (inv1 r))
    Assert.Equal(owed, (outstanding r (inv1 r)).Minor)
    Assert.Equal(owed, bal r "ar")

let private secondInvoice: Step =
    onBooks (fun b ->
        (if b.IssuedFrom.ContainsKey "D-2" then Ok b else saveDraft ledgerContext { draft with DraftId = "D-2" } b)
        |> Result.bind (issue ledgerContext { issueRequest with DraftId = "D-2"; InvoiceId = "INV-002"; JournalEntryId = "JE-INV-2"; ObligationId = "OBL-002" })
        |> Result.map fst)

/// Billing from sources: rate card, engagement with a fixed fee and
/// milestones, a billable expense and imported time, then one proposal.
let private billed (byMilestone: bool) (shape: Summa.Ledger.Billing.ProposalRequest -> Summa.Ledger.Billing.ProposalRequest) : Step list =
    let accounts: Summa.Ledger.Billing.BillingAccounts = { TimeRevenue = "revenue"; FeeRevenue = "revenue"; ReimbursedExpenses = "revenue" }
    let card: Summa.Ledger.Sources.RateCard = { Rates = [ Summa.Ledger.Sources.Everyone, usd 15000L ]; Roles = Map.empty }

    let engagement =
        { Id = "ENG-1"; CustomerId = abc.Id; Name = "Assessment"; Currency = "USD"; FixedFee = Some(usd 1500000L)
          Milestones = if byMilestone then [ { Id = "kickoff"; Label = "Kickoff"; Amount = MilestoneFixed(usd 200000L); CompletedOn = None } ] else []
          Terms = Some(Net 15) }

    let expense: Summa.Ledger.Sources.Expense =
        { Id = "EXP-1"; Date = oct 3; Description = "Flight"; Amount = usd 42000L; ExpenseAccountId = "software"; PaidFromAccountId = "cash"
          CustomerId = Some abc.Id; ProjectId = Some "PRJ-ARCH"; EngagementId = Some "ENG-1"; Billable = true; JournalEntryId = "JE-EXP-1" }

    let request: Summa.Ledger.Billing.ProposalRequest =
        { ProposalId = "P-1"; CustomerId = abc.Id; EngagementId = Some "ENG-1"; Currency = "USD"; Time = []; Grouping = []
          FixedFee = false; Milestones = []; Expenses = []; Manual = []; Accounts = accounts }

    // Master-data saves are audited even when nothing changes, so the
    // setup is saved once; the financial steps are what must be idempotent.
    [ onBooks (fun b -> if b.Rates = card then Ok b else Summa.Ledger.Billing.saveRateCard ledgerContext card b)
      onBooks (fun b -> if b.Engagements.ContainsKey "ENG-1" then Ok b else Summa.Ledger.Billing.saveEngagement ledgerContext engagement b)
      (if byMilestone then onBooks (Summa.Ledger.Billing.completeMilestone ledgerContext "ENG-1" "kickoff" (oct 5)) else Ok)
      lift (Summa.Ledger.Billing.recordExpense ledgerContext expense)
      lift (fun r -> Summa.Ledger.Billing.importTime ledgerContext (sourceTime "pub-1" "act-1" 1) r |> Result.map fst)
      // Proposing again after acceptance is refused (IdReused): its sources
      // are billed. Safe, so the retry is checked up to acceptance.
      lift (fun r -> if r.Books.Invoices.ContainsKey "INV-002" then Ok r else Summa.Ledger.Billing.propose ledgerContext (shape request) r)
      lift (fun r ->
          if r.Books.Invoices.ContainsKey "INV-002" then Ok r
          else Summa.Ledger.Billing.markReady ledgerContext false "P-1" r |> Result.bind (Summa.Ledger.Billing.accept ledgerContext "P-1" { issueRequest with DraftId = "PD-1"; InvoiceId = "INV-002"; JournalEntryId = "JE-INV-2"; ObligationId = "OBL-002" }) |> Result.map fst) ]

let private billedFrom (isSource: Summa.Ledger.Sources.LineSource -> bool) (r: Receivables) =
    let invoice = r.Books.Invoices["INV-002"]
    Assert.Contains(invoice.Lines, fun l -> isSource l.Source)
    Assert.Equal(invoice.Total.Minor, (outstanding r invoice).Minor)
    Assert.Equal(total + invoice.Total.Minor, bal r "ar")
    Assert.Equal(invoice.Total, r.Books.Obligations["OBL-002"].OriginalAmount)

let private scenarios: Map<string, Scenario> =
    Map.ofList
        [ "01 full invoice payment",
          { Steps = [ pay "PAY-1" total (oct 20); alloc "AL-1" "PAY-1" "INV-001" total ]
            Audit = [ "payment-recorded"; "payment-allocated" ]
            OtherCash = 0L
            Check = fun r -> expectStatus Paid 0L r; Assert.Equal(total, bal r "cash") }
          "02 partial payment",
          { Steps = [ pay "PAY-1" 200000L (oct 20); alloc "AL-1" "PAY-1" "INV-001" 200000L ]
            Audit = [ "payment-recorded"; "payment-allocated" ]
            OtherCash = 0L
            Check = expectStatus PartiallyPaid 405000L }
          "03 multiple payments",
          { Steps = [ pay "PAY-1" 300000L (oct 20); alloc "AL-1" "PAY-1" "INV-001" 300000L; pay "PAY-2" 305000L (oct 27); alloc "AL-2" "PAY-2" "INV-001" 305000L ]
            Audit = [ "payment-allocated"; "payment-allocated" ]
            OtherCash = 0L
            Check = fun r -> expectStatus Paid 0L r; Assert.Equal(Some(oct 27), paidAt r (inv1 r)) }
          "04 one payment across multiple invoices",
          { Steps = [ secondInvoice; pay "PAY-1" (2L * total) (oct 20); alloc "AL-1" "PAY-1" "INV-001" total; alloc "AL-2" "PAY-1" "INV-002" total ]
            Audit = [ "invoice-issued"; "payment-recorded"; "payment-allocated"; "payment-allocated" ]
            OtherCash = 0L
            Check = fun r -> Assert.All(r.Books.Invoices.Values, fun i -> Assert.Equal(Paid, status r i)); Assert.Equal(0L, unallocated r r.Payments["PAY-1"] |> _.Minor) }
          "05 customer overpayment",
          { Steps = [ pay "PAY-1" 700000L (oct 20); alloc "AL-1" "PAY-1" "INV-001" total; lift (creditUnapplied ledgerContext receivableAccounts { CreditId = "CR-1"; PaymentId = "PAY-1"; Date = oct 20; JournalEntryId = "JE-CR-1" }) ]
            Audit = [ "payment-allocated"; "customer-credit-recognised" ]
            OtherCash = 0L
            Check = fun r -> expectStatus Paid 0L r; Assert.Equal(95000L, bal r "credits"); Assert.Equal(700000L, bal r "cash"); Assert.Equal(total, bal r "revenue") }
          "06 deposit before invoicing",
          { Steps =
              [ lift (recordDeposit ledgerContext receivableAccounts { Id = "DEP-1"; CustomerId = abc.Id; DateReceived = oct 1; Amount = usd 100000L; Method = Wire; Reference = "W-1"; JournalEntryId = "JE-DEP-1" })
                lift (apply ledgerContext receivableAccounts { ApplicationId = "APP-1"; Source = FromDeposit "DEP-1"; InvoiceId = "INV-001"; Amount = usd 100000L; Date = oct 8; JournalEntryId = "JE-APP-1" }) ]
            Audit = [ "deposit-recorded"; "credit-applied" ]
            OtherCash = 0L
            Check = fun r -> expectStatus PartiallyPaid 505000L r; Assert.Equal(0L, bal r "deposits"); Assert.Equal(total, bal r "revenue") }
          "07 invoice void",
          { Steps = [ lift (Summa.Ledger.Corrections.voidInvoice ledgerContext { InvoiceId = "INV-001"; Reason = "Issued in error"; Date = oct 9; JournalEntryId = "JE-VOID-1" }) ]
            Audit = [ "invoice-voided" ]
            OtherCash = 0L
            Check = fun r -> expectStatus Voided 0L r; Assert.True r.Books.Obligations["OBL-001"].Cancelled; Assert.Equal(0L, bal r "revenue"); Assert.True(r.Books.Invoices.ContainsKey "INV-001") }
          "08 credit memo",
          { Steps =
              [ lift (issueCreditMemo ledgerContext receivableAccounts { Id = "CM-1"; CustomerId = abc.Id; InvoiceId = Some "INV-001"; Amount = usd 50000L; RevenueAccountId = "revenue"; Reason = "Goodwill"; IssueDate = oct 9; JournalEntryId = "JE-CM-1"; Lines = [] })
                lift (apply ledgerContext receivableAccounts { ApplicationId = "APP-1"; Source = FromCreditMemo "CM-1"; InvoiceId = "INV-001"; Amount = usd 50000L; Date = oct 9; JournalEntryId = "JE-APP-1" }) ]
            Audit = [ "credit-memo-issued"; "credit-applied" ]
            OtherCash = 0L
            Check = fun r -> expectStatus PartiallyPaid 555000L r; Assert.Equal(555000L, bal r "revenue"); Assert.Equal(0L, bal r "credits") }
          "09 refund",
          { Steps =
              [ pay "PAY-1" 700000L (oct 20); alloc "AL-1" "PAY-1" "INV-001" total
                lift (creditUnapplied ledgerContext receivableAccounts { CreditId = "CR-1"; PaymentId = "PAY-1"; Date = oct 20; JournalEntryId = "JE-CR-1" })
                lift (refund ledgerContext receivableAccounts { Id = "RF-1"; CustomerId = abc.Id; Source = FromCredit "CR-1"; Amount = usd 95000L; Date = oct 22; Method = Ach; Reference = "OUT-1"; JournalEntryId = "JE-RF-1" }) ]
            Audit = [ "customer-credit-recognised"; "refund-paid" ]
            OtherCash = 0L
            Check = fun r -> Assert.Equal(0L, bal r "credits"); Assert.Equal(total, bal r "cash"); Assert.True(r.Payments.ContainsKey "PAY-1") }
          "10 payment reversal",
          { Steps =
              [ pay "PAY-1" total (oct 20); alloc "AL-1" "PAY-1" "INV-001" total
                lift (reversePayment ledgerContext receivableAccounts { PaymentId = "PAY-1"; Reason = "Bounced check"; Date = oct 25; JournalEntryPrefix = "JE-REV-1" }) ]
            Audit = [ "payment-allocated"; "payment-reversed" ]
            OtherCash = 0L
            Check = fun r -> expectStatus Issued total r; Assert.Equal(0L, bal r "cash"); Assert.True(r.Payments.ContainsKey "PAY-1") }
          "11 bad debt write-off",
          { Steps =
              [ pay "PAY-1" 400000L (oct 20); alloc "AL-1" "PAY-1" "INV-001" 400000L
                lift (writeOff ledgerContext receivableAccounts { Id = "WO-1"; InvoiceId = "INV-001"; Amount = usd 205000L; Reason = "Client insolvent"; Date = DateOnly(2026, 12, 1); JournalEntryId = "JE-WO-1" }) ]
            Audit = [ "payment-allocated"; "invoice-written-off" ]
            OtherCash = 0L
            Check = fun r -> expectStatus WrittenOff 0L r; Assert.Equal(205000L, bal r "baddebt"); Assert.Equal(usd 205000L, badDebt "USD" r); Assert.Equal(total, bal r "revenue") }
          "12 hourly invoice",
          { Steps = billed true (fun p -> { p with Time = [ "pub-1" ] })
            Audit = [ "invoice-issued" ]
            OtherCash = -42000L
            Check = billedFrom (function Summa.Ledger.Sources.TimeSource _ -> true | _ -> false) }
          "13 fixed-fee invoice",
          { Steps = billed false (fun p -> { p with FixedFee = true })
            Audit = [ "invoice-issued" ]
            OtherCash = -42000L
            Check = billedFrom (function Summa.Ledger.Sources.FixedFeeSource "ENG-1" -> true | _ -> false) }
          "14 milestone invoice",
          { Steps = billed true (fun p -> { p with Milestones = [ "kickoff" ] })
            Audit = [ "invoice-issued" ]
            OtherCash = -42000L
            Check = billedFrom (function Summa.Ledger.Sources.MilestoneSource("ENG-1", "kickoff") -> true | _ -> false) }
          "15 reimbursable expense",
          { Steps = billed true (fun p -> { p with Expenses = [ "EXP-1" ] })
            Audit = [ "invoice-issued" ]
            OtherCash = -42000L
            Check = billedFrom (function Summa.Ledger.Sources.ExpenseSource "EXP-1" -> true | _ -> false) }
          "16 overdue invoice aging",
          { Steps = [ pay "PAY-1" 100000L (oct 20); alloc "AL-1" "PAY-1" "INV-001" 100000L ]
            Audit = [ "payment-allocated" ]
            OtherCash = 0L
            Check =
              fun r ->
                  let today = DateOnly(2027, 1, 15)
                  Assert.True(isOverdue today r (inv1 r))
                  Assert.False(isOverdue (DateOnly(2026, 11, 6)) r (inv1 r))
                  Assert.Equal(Days61To90, bucket today (inv1 r).DueDate)
                  let row = aging "USD" today r |> List.exactlyOne
                  Assert.Equal(505000L, row.Total.Minor) }
          "17 opening balance migration",
          { Steps =
              [ onLedger (Summa.Ledger.Periods.postOpeningBalances ledgerContext { EntryId = "JE-OPEN"; MigrationDate = DateOnly(2026, 1, 1); Lines = [ "cash", Debit(usd 1000000L); "equity", Credit(usd 1000000L) ]; Reference = Some "QuickBooks 2025-12-31" }) ]
            Audit = [ "opening-balances-posted" ]
            OtherCash = 1000000L
            Check = fun r -> Assert.Equal(1000000L, bal r "cash"); Assert.Equal(1000000L, bal r "equity"); Assert.Equal(Summa.Ledger.Periods.OpeningBalance(DateOnly(2026, 1, 1)), Summa.Ledger.Periods.kindOf r.Books.Ledger.Entries["JE-OPEN"]) }
          "18 manual CPA adjustment",
          { Steps =
              [ onLedger (Summa.Ledger.Periods.postAdjusting { ledgerContext with Who = "github:cpa" } { EntryId = "JE-ADJ-1"; Date = DateOnly(2026, 12, 31); Description = "Accrue December software"; Kind = Summa.Ledger.Periods.Accrual; Reference = Some "WP-14.2"
                                                                                                         Lines = [ { AccountId = "software"; Side = Debit(usd 9900L); Memo = None; Dimensions = noDimensions }; { AccountId = "salestax"; Side = Credit(usd 9900L); Memo = None; Dimensions = noDimensions } ] }) ]
            Audit = [ "journal-entry-posted" ]
            OtherCash = 0L
            Check = fun r -> Assert.Equal(9900L, bal r "software"); Assert.Equal("adjustment:accrual:WP-14.2", r.Books.Ledger.Entries["JE-ADJ-1"].Source); Assert.Equal("github:cpa", (List.last r.Books.Ledger.Audit).Who) }
          "19 duplicate command retry",
          { Steps =
              [ pay "PAY-1" total (oct 20)
                lift (fun r -> receive ledgerContext { r.Payments["PAY-1"] with Id = "PAY-1-DUP" } r |> Result.map fst)
                onBooks (fun b -> issue ledgerContext issueRequest b |> Result.map fst)
                alloc "AL-1" "PAY-1" "INV-001" total ]
            Audit = [ "payment-recorded"; "payment-allocated" ]
            OtherCash = 0L
            Check = fun r -> Assert.Equal<string list>([ "PAY-1" ], r.Payments |> Map.keys |> List.ofSeq); Assert.Equal(1, r.Books.Invoices.Count); expectStatus Paid 0L r }
          "20 closed-period posting rejection",
          { Steps =
              [ onLedger (fun l -> Ok(if periodState l (oct 1) = Closed then l else closePeriod ledgerContext (2026, 10) l)); pay "PAY-1" total (oct 20)
                fun r ->
                    match allocate ledgerContext allocation r with
                    | Error [ AllocationLedgerProblems [ PeriodNotOpen(2026, 10) ] ] -> Ok r
                    | other -> Error $"posting into a closed period was not refused: %A{other |> Result.map ignore}" ]
            Audit = [ "period-closed"; "payment-recorded" ]
            OtherCash = 0L
            Check = fun r -> expectStatus Issued total r; Assert.Empty r.Allocations; Assert.Equal(Closed, periodState r.Books.Ledger (oct 20)) } ]

let scenarioNames = scenarios |> Map.keys |> Seq.fold (fun (data: TheoryData<string>) name -> data.Add name; data) (TheoryData<string>())

let private runAll (steps: Step list) (r: Receivables) =
    steps |> List.fold (fun state step -> state |> Result.bind step) (Ok r)

[<Theory; MemberData(nameof scenarioNames)>]
let ``each v0.2 required scenario holds for state, ledger, balances, obligations, audit and idempotency`` (name: string) =
    let scenario = scenarios[name]
    let before = issued ()
    let after = runAll scenario.Steps before |> Result.defaultWith (fun e -> failwith $"{name}: {e}")
    scenario.Check after
    ReceivablePropertyTests.soundWith scenario.OtherCash after
    // Obligations: every issued invoice has one for its total, cancelled only when voided.
    for KeyValue(id, i) in after.Books.Invoices do
        let o = after.Books.Obligations[i.ObligationId]
        Assert.Equal(i.Total, o.OriginalAmount)
        Assert.Equal(after.Voids.ContainsKey id, o.Cancelled)
    // Audit: the expected events were appended, in order, by who acted.
    let appended = after.Books.Ledger.Audit |> List.skip before.Books.Ledger.Audit.Length |> List.map _.What
    let rec inOrder expected seen =
        match expected, seen with
        | [], _ -> true
        | _, [] -> false
        | e :: es, s :: ss -> if e = s then inOrder es ss else inOrder expected ss
    Assert.True(inOrder scenario.Audit appended, $"{name}: audit {appended} lacks {scenario.Audit}")
    // Idempotency: every step again changes nothing.
    scenario.Steps
    |> List.iteri (fun i step ->
        match step after with
        | Ok again when again = after -> ()
        | Ok again ->
            let audit = again.Books.Ledger.Audit |> List.skip after.Books.Ledger.Audit.Length |> List.map _.What
            failwith $"{name}: running step {i + 1} again changed the books (audit {audit})"
        | Error e -> failwith $"{name}: running step {i + 1} again was refused: {e}")

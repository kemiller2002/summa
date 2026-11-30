/// SUM3-042 property tests of receivables: random sequences of payments,
/// allocations, credits, deposits, credit memos, applications, refunds,
/// reversals, write-offs and voids, each retried, over generated invoices.
/// After every step: for every invoice paid + outstanding + written off =
/// its total; for every payment allocated <= received; every liability and
/// AR agrees with the records; every invariant holds; a retry changes
/// nothing; and the books survive storage as records unchanged.
module Summa.Storage.Tests.ReceivablePropertyTests

open System
open Xunit
open Arca
open FsCheck
open FsCheck.FSharp
open Summa.Ledger.Money
open Summa.Ledger.Ledger
open Summa.Ledger.Invoicing
open Summa.Ledger.Payments
open Summa.Ledger.Credits
open Summa.Storage
open Summa.Storage.Tests.Books
open Summa.Storage.Tests.Generators

/// One step, with indices resolved against the books at the time and
/// shares (percent, sometimes over 100) of what is available.
type Op =
    | Pay of toXyz: bool * amount: int64 * day: int
    | Allocate of payment: int * invoice: int * share: int
    | Credit of payment: int
    | Deposit of toXyz: bool * amount: int64
    | Memo of invoice: int * share: int
    | Apply of source: int * invoice: int * share: int
    | Refund of source: int * share: int
    | Reverse of payment: int
    | WriteOff of invoice: int * share: int
    | Void of invoice: int

let private share = Gen.frequency [ 4, Gen.constant 100; 5, Gen.choose (1, 99); 1, Gen.choose (101, 150) ]
let private index = Gen.choose (0, 7)

let private op: Gen<Op> =
    Gen.frequency
        [ 5, Gen.map3 (fun x a d -> Pay(x, a, d)) (Gen.elements [ true; false ]) (int64Between 1L 2_000_000L) (Gen.choose (11, 31))
          6, Gen.map3 (fun p i s -> Allocate(p, i, s)) index index share
          2, Gen.map Credit index
          2, Gen.map2 (fun x a -> Deposit(x, a)) (Gen.elements [ true; false ]) (int64Between 1L 500_000L)
          2, Gen.map2 (fun i s -> Memo(i, s)) index share
          3, Gen.map3 (fun s i p -> Apply(s, i, p)) index index share
          2, Gen.map2 (fun s p -> Refund(s, p)) index share
          2, Gen.map Reverse index
          2, Gen.map2 (fun i s -> WriteOff(i, s)) index share
          1, Gen.map Void index ]

let private customers = openBooks taxedChart |> saveCustomer ledgerContext abc |> saveCustomer ledgerContext xyz

/// Issues each generated draft that is issuable, numbering them in order.
let private issueAll (drafts: DraftInvoice list) =
    drafts
    |> List.indexed
    |> List.fold
        (fun (books: Books) (i, d) ->
            let saved = saveDraft ledgerContext { d with DraftId = $"D-{i}" } books |> ok
            let request = { issueAs $"D-{i}" (books.Invoices.Count + 1) (DateOnly(2026, 10, 1 + i)) with ExpectedVersion = saved.Drafts[$"D-{i}"].Version }

            match issue ledgerContext request saved with
            | Ok(issued, _) -> issued
            | Error _ -> books)
        customers

let private invoices =
    Gen.choose (1, 4)
    |> Gen.bind (fun n -> [ 1..n ] |> List.map (fun i -> Gen.elements [ abc.Id; xyz.Id ] |> Gen.bind (invoiceDraft $"D-{i}")) |> Gen.sequenceToList)
    |> Gen.map (issueAll >> start)

let scenario: Gen<Receivables * Op list> = Gen.zip invoices (Gen.listOf op |> Gen.resize 30)

let private pick (index: int) (items: 'a list) = if items.IsEmpty then None else Some items[index % items.Length]
let private part (percent: int) (m: Money) = { m with Minor = max 1L (m.Minor * int64 percent / 100L) }
let private keys (m: Map<string, 'a>) = m |> Map.toList |> List.map fst

let private sources (r: Receivables) =
    (keys r.Credits |> List.map FromCredit) @ (keys r.Deposits |> List.map FromDeposit) @ (keys r.CreditMemos |> List.map FromCreditMemo)

let private lift (f: Receivables -> Result<Receivables, 'e>) r = f r |> Result.mapError (sprintf "%A")

/// The concrete command a step stands for on these books, if it applies to anything.
let private resolve (n: int) (step: Op) (r: Receivables) : (Receivables -> Result<Receivables, string>) option =
    let invoice i = pick i (r.Books.Invoices |> Map.toList |> List.map snd)
    let paymentAt p = pick p (r.Payments |> Map.toList |> List.map snd)
    let day = DateOnly(2026, 11, 1 + n % 28)

    match step with
    | Pay(toXyz, amount, d) ->
        let payment = { payment with Id = $"PAY-{n}"; CustomerId = (if toXyz then xyz.Id else abc.Id); Amount = usd amount; DateReceived = DateOnly(2026, 10, d); Reference = $"REF-{n}" }
        Some(lift (recordPayment ledgerContext payment))
    | Allocate(p, i, s) ->
        Option.map2
            (fun (pay: Payment) (inv: IssuedInvoice) ->
                let room = min (unallocated r pay).Minor (outstanding r inv).Minor |> max 1L
                lift (allocate ledgerContext { allocation with AllocationId = $"AL-{n}"; PaymentId = pay.Id; InvoiceId = inv.InvoiceId; Amount = part s (usd room); JournalEntryId = $"JE-AL-{n}" }))
            (paymentAt p)
            (invoice i)
    | Credit p -> paymentAt p |> Option.map (fun pay -> lift (creditUnapplied ledgerContext receivableAccounts { CreditId = $"CR-{n}"; PaymentId = pay.Id; Date = day; JournalEntryId = $"JE-CR-{n}" }))
    | Deposit(toXyz, amount) ->
        let deposit: Deposit = { Id = $"DEP-{n}"; CustomerId = (if toXyz then xyz.Id else abc.Id); DateReceived = day; Amount = usd amount; Method = Wire; Reference = $"W-{n}"; JournalEntryId = $"JE-DEP-{n}" }
        Some(lift (recordDeposit ledgerContext receivableAccounts deposit))
    | Memo(i, s) ->
        invoice i
        |> Option.map (fun inv ->
            lift (issueCreditMemo ledgerContext receivableAccounts { Id = $"CM-{n}"; CustomerId = inv.CustomerId; InvoiceId = Some inv.InvoiceId; Amount = part s inv.Total; RevenueAccountId = "revenue"; Reason = "Goodwill"; IssueDate = day; JournalEntryId = $"JE-CM-{n}"; Lines = [] }))
    | Apply(src, i, s) ->
        Option.map2
            (fun source (inv: IssuedInvoice) ->
                let left = remaining r source |> Option.map _.Minor |> Option.defaultValue 1L
                let room = min left (outstanding r inv).Minor |> max 1L
                lift (apply ledgerContext receivableAccounts { ApplicationId = $"APP-{n}"; Source = source; InvoiceId = inv.InvoiceId; Amount = part s (usd room); Date = day; JournalEntryId = $"JE-APP-{n}" }))
            (pick src (sources r))
            (invoice i)
    | Refund(src, s) ->
        pick src (sources r)
        |> Option.map (fun source ->
            let customer =
                match source with
                | FromCredit id -> r.Credits[id].CustomerId
                | FromDeposit id -> r.Deposits[id].CustomerId
                | FromCreditMemo id -> r.CreditMemos[id].CustomerId

            let left = remaining r source |> Option.map _.Minor |> Option.defaultValue 1L |> max 1L
            lift (refund ledgerContext receivableAccounts { Id = $"RF-{n}"; CustomerId = customer; Source = source; Amount = part s (usd left); Date = day; Method = Ach; Reference = $"OUT-{n}"; JournalEntryId = $"JE-RF-{n}" }))
    | Reverse p -> paymentAt p |> Option.map (fun pay -> lift (reversePayment ledgerContext receivableAccounts { PaymentId = pay.Id; Reason = "Bounced"; Date = day; JournalEntryPrefix = $"JE-REV-{n}" }))
    | WriteOff(i, s) ->
        invoice i
        |> Option.map (fun inv ->
            lift (writeOff ledgerContext receivableAccounts { Id = $"WO-{n}"; InvoiceId = inv.InvoiceId; Amount = part s (outstanding r inv |> fun o -> usd (max 1L o.Minor)); Reason = "Uncollectible"; Date = day; JournalEntryId = $"JE-WO-{n}" }))
    | Void i ->
        invoice i
        |> Option.map (fun inv -> lift (Summa.Ledger.Corrections.voidInvoice ledgerContext { InvoiceId = inv.InvoiceId; Reason = "Issued in error"; Date = day; JournalEntryId = $"JE-VOID-{n}" }))

let private total (amounts: Money list) = amounts |> List.sumBy _.Minor
let private bal (r: Receivables) (account: string) = (balance r.Books.Ledger "USD" (DateOnly(2027, 1, 1)) account).Minor

/// Every receivables invariant SUM3-042 names, and the ledger's agreement
/// with the records; `otherCash` is cash moved by entries outside
/// receivables (expenses, opening balances).
let soundWith (otherCash: int64) (r: Receivables) =
    match Invariants.check r with
    | [] -> ()
    | violations -> failwith $"%A{violations}"

    for KeyValue(id, i) in r.Books.Invoices do
        let paid, owed, off = amountPaid r i, outstanding r i, writtenOff r i

        if r.Voids.ContainsKey id then
            if paid.Minor <> 0L || owed.Minor <> 0L || off.Minor <> 0L then failwith $"voided {id} still carries amounts"
        elif paid.Minor + owed.Minor + off.Minor <> i.Total.Minor || owed.Minor < 0L then
            failwith $"{id}: paid {paid} + outstanding {owed} + written off {off} is not its total {i.Total}"

    for KeyValue(id, p) in r.Payments do
        if (unallocated r p).Minor < 0L then failwith $"{id}: more is allocated than was received"

    let held source = remaining r source |> Option.map _.Minor |> Option.defaultValue 0L

    for source in sources r do
        if held source < 0L then failwith $"%A{source} holds a negative amount"

    let receivable = r.Books.Invoices |> Map.toList |> List.sumBy (fun (_, i) -> (outstanding r i).Minor)
    let ar, customerCredits, customerDeposits, cashHeld = bal r "ar", bal r "credits", bal r "deposits", bal r "cash"
    if ar <> receivable then failwith $"AR is {ar} but the invoices owe {receivable}"
    let credits = (keys r.Credits |> List.map FromCredit) @ (keys r.CreditMemos |> List.map FromCreditMemo) |> List.sumBy held
    if customerCredits <> credits then failwith $"customer credits are {customerCredits} but the credits hold {credits}"
    let deposits = keys r.Deposits |> List.sumBy (FromDeposit >> held)
    if customerDeposits <> deposits then failwith $"customer deposits are {customerDeposits} but the deposits hold {deposits}"

    let live = liveAllocations r |> List.map _.Amount |> total
    let credited = r.Credits |> Map.toList |> List.filter (fun (_, c) -> not (r.Reversals.ContainsKey c.SourcePaymentId)) |> List.map (snd >> _.Amount) |> total
    let cash = otherCash + live + credited + (r.Deposits |> Map.toList |> List.map (snd >> _.Amount) |> total) - (r.Refunds |> Map.toList |> List.map (snd >> _.Amount) |> total)
    if cashHeld <> cash then failwith $"cash is {cashHeld} but receipts less refunds are {cash}"

let sound (r: Receivables) = soundWith 0L r

/// Runs the steps, retrying each once, checking soundness after every one.
let private run (start: Receivables, steps: Op list) =
    sound start

    steps
    |> List.indexed
    |> List.fold
        (fun r (n, step) ->
            match resolve n step r with
            | None -> r
            | Some command ->
                match command r with
                | Error _ -> r
                | Ok next ->
                    sound next

                    match command next with
                    | Ok again when again = next -> next
                    | other -> failwith $"retrying step {n} (%A{step}) changed the books: %A{other |> Result.map (fun _ -> ())}")
        start

[<Fact>]
let ``every invoice, payment, credit and the ledger stay consistent under any sequence of receivables operations`` () =
    check 250 (Arb.fromGen scenario) (run >> ignore)

let private stored (r: Receivables) =
    FinancialRecords.toRecords r
    |> Result.bind FinancialRecords.contents
    |> ok
    |> Map.toList
    |> List.mapi (fun i (p, (_, content)) -> ({ Path = RelativePath.parse p |> Result.defaultWith (failwithf "%A"); Content = content; Revision = Revision $"r{i}" }: StoredObject))

[<Fact>]
let ``whatever the operations, the books survive storage as records unchanged, in any order`` () =
    check 60 (Arb.fromGen scenario) (fun s ->
        let r = run s
        let objects = stored r
        let loaded = FinancialRecords.load objects
        Assert.Empty loaded.Problems
        let reloaded = FinancialRecords.load (List.rev objects)
        Assert.Empty reloaded.Problems

        for books in [ loaded.State; reloaded.State ] do
            Assert.True((books.Payments = r.Payments && books.Credits = r.Credits && books.Deposits = r.Deposits && books.Refunds = r.Refunds))
            Assert.True((books.WriteOffs = r.WriteOffs && books.Voids = r.Voids && books.Reversals = r.Reversals && books.CreditMemos = r.CreditMemos))
            Assert.Equal<Set<string>>(r.Allocations |> List.map _.Id |> Set.ofList, books.Allocations |> List.map _.Id |> Set.ofList)
            Assert.True((books.Books.Invoices = r.Books.Invoices && books.Books.Ledger.Entries = r.Books.Ledger.Entries))
            sound books)

[<Fact>]
let ``importing the same published time any number of times bills it once`` () =
    let publication =
        Gen.map3 (fun n minutes times -> sourceTime $"pub-{n}" $"act-{n}" 1 |> fun t -> { t with BillableMinutes = minutes; ExactMinutes = minutes }, times) (Gen.choose (1, 50)) (Gen.choose (1, 600)) (Gen.choose (1, 10))

    check 100 (Arb.fromGen (Gen.listOf publication |> Gen.map (List.distinctBy (fun (t, _) -> t.PublicationId)))) (fun publications ->
        let once = publications |> List.fold (fun r (t, _) -> Summa.Ledger.Billing.importTime ledgerContext t r |> ok |> fst) (start customers)
        let repeated = publications |> List.fold (fun r (t, times) -> List.replicate times t |> List.fold (fun r t -> Summa.Ledger.Billing.importTime ledgerContext t r |> ok |> fst) r) (start customers)
        Assert.True((once = repeated))
        Assert.Equal(publications |> List.map (fun (t, _) -> t.PublicationId) |> List.distinct |> List.length, once.Books.Time.Count))

[<Fact>]
let ``regression: a credit from a reversed payment can no longer be applied or refunded`` () =
    let day = DateOnly(2026, 10, 25)
    let r = full ()
    let r = recordPayment ledgerContext { payment with Id = "PAY-9"; Amount = usd 10000L; Reference = "CHK-9" } r |> ok
    let r = creditUnapplied ledgerContext receivableAccounts { CreditId = "CR-9"; PaymentId = "PAY-9"; Date = day; JournalEntryId = "JE-CR-9" } r |> ok
    let r = reversePayment ledgerContext receivableAccounts { PaymentId = "PAY-9"; Reason = "Bounced check"; Date = day; JournalEntryPrefix = "JE-REV-9" } r |> ok
    Assert.Equal(Some(usd 0L), remaining r (FromCredit "CR-9"))

    match refund ledgerContext receivableAccounts { Id = "RF-9"; CustomerId = abc.Id; Source = FromCredit "CR-9"; Amount = usd 10000L; Date = day; Method = Ach; Reference = "OUT-9"; JournalEntryId = "JE-RF-9" } r with
    | Error [ ExceedsRemaining _ ] -> ()
    | other -> failwith $"%A{other |> Result.map (fun _ -> ())}"

    sound r

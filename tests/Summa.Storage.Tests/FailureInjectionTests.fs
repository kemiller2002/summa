/// SUM3-043 failure injection at the Arca port: storage unavailable after a
/// command was validated, typed write failures and conflicts, network
/// faults that throw, a crash after a commit landed, a non-atomic partial
/// write, the same payment event retried ten times, two allocations racing,
/// and delivery failing after issue. Through every one the books stay
/// financially correct: nothing half-written counts, nothing lands twice,
/// and a retry has exactly one effect.
module Summa.Storage.Tests.FailureInjectionTests

open System
open Xunit
open Arca
open FsCheck.FSharp
open Summa.Ledger.Invoicing
open Summa.Ledger.Payments
open Summa.Access
open Summa.Access.Access
open Summa.Storage
open Summa.Storage.Commands
open Summa.Storage.Tests.Books
open Summa.Storage.Tests.Support

let private kevin = Actor.person "583231" "kevin" "corr-fi-1"

/// Where a fault strikes, and what it does there.
type Port =
    | AtRead
    | AtCommit

type Fault =
    /// The provider answers with a typed failure.
    | Fails of StorageFailure
    /// The connection drops: the call throws, nothing reached the store.
    | Drops
    /// The commit lands, then the connection drops before the reply.
    | LandsThenDrops
    /// A writer without atomic commits crashes after writing only the
    /// operation's files whose path holds this text.
    | WritesOnlyThenDrops of pathPart: string

exception ConnectionDropped

/// The store's provider with scripted faults: each call at a port takes the
/// next fault planned for that port, if any; the rest pass through.
let private faulty (store: InMemoryStore) (plan: (Port * Fault) list) =
    let pending = ref plan

    let next port =
        match pending.Value |> List.tryFindIndex (fst >> (=) port) with
        | Some i ->
            let fault = snd pending.Value[i]
            pending.Value <- List.removeAt i pending.Value
            Some fault
        | None -> None

    { store.Provider with
        Read =
            fun ns path ->
                match next AtRead with
                | Some(Fails failure) -> async.Return(Error failure)
                | Some _ -> async { return raise ConnectionDropped }
                | None -> store.Provider.Read ns path
        Commit =
            fun operation ->
                match next AtCommit with
                | Some(Fails failure) -> async.Return(Error failure)
                | Some Drops -> async { return raise ConnectionDropped }
                | Some LandsThenDrops ->
                    async {
                        let! _ = store.Provider.Commit operation
                        return raise ConnectionDropped
                    }
                | Some(WritesOnlyThenDrops part) ->
                    for change in operation.Changes do
                        match change with
                        | Change.Create(path, content)
                        | Change.Update(path, content, _) when (RelativePath.render path).Contains part ->
                            store.WriteExternally(operation.Namespace.Location, RelativePath.render operation.Namespace.Root + "/" + RelativePath.render path, Some content)
                        | _ -> ()

                    async { return raise ConnectionDropped }
                | None -> store.Provider.Commit operation }

let private founded () =
    let binding = bindingOf production
    let store = InMemoryStore()
    let ns = Storage.organizationNamespace production binding "org_acme" |> ok
    let found = Governance.found production binding RepositoryVisibility.Private None (context "found") acme { PrincipalId = "github:583231"; Kind = Human; DisplayName = "kevin" } |> ok
    store.Provider.Commit found |> Async.RunSynchronously |> ok |> ignore
    store, ns

let private request capability key transition : Request<_> =
    { Actor = kevin; Capability = capability; Summary = key; IdempotencyKey = $"cmd-{key}-0001"; Transition = transition }

/// Runs a command; a thrown network fault comes back as Choice2Of2.
let private runOn provider ns capability key transition =
    execute provider defaultApprovalGates ns 3 (request capability key transition) |> Async.Catch |> Async.RunSynchronously

let private run (store: InMemoryStore) ns capability key transition =
    match runOn store.Provider ns capability key transition with
    | Choice1Of2 result -> result
    | Choice2Of2 ex -> raise ex

let private setUp (r: Receivables) =
    Ok { r with Books = openBooks Generators.taxedChart |> saveCustomer ledgerContext abc |> saveCustomer ledgerContext xyz }

let private issueDraft (r: Receivables) =
    (if r.Books.IssuedFrom.ContainsKey draft.DraftId then Ok r.Books else saveDraft ledgerContext draft r.Books)
    |> Result.bind (issue ledgerContext issueRequest)
    |> Result.map (fun (books, _) -> { r with Books = books })

/// The books as stored, read back through the provider; their load problems.
let private stored (store: InMemoryStore) ns =
    let objects = readAll store.Provider ns |> Async.RunSynchronously |> ok
    FinancialRecords.load (objects |> List.filter (fun o -> Layout.keyOf o.Path |> Option.exists (fun k -> FinancialRecords.isFinancial k.Type)))

let private soundStore (store: InMemoryStore) ns =
    let loaded = stored store ns
    Assert.Empty loaded.Problems
    ReceivablePropertyTests.sound loaded.State
    loaded.State

let private snapshot (store: InMemoryStore) = store.State.Objects, store.State.History.Length

let private ready () =
    let store, ns = founded ()
    run store ns ManageSettings "chart" setUp |> ok |> ignore
    store, ns

let private failures: (string * StorageFailure) list =
    [ "provider down", StorageFailure.ProviderFailed("github-503", false, "service unavailable")
      "provider transient", StorageFailure.ProviderFailed("github-502", true, "bad gateway")
      "rate limited", StorageFailure.RateLimited(Some(TimeSpan.FromSeconds 30.0), None)
      "conflicted every time", StorageFailure.Conflicted [] ]

[<Fact>]
let ``storage failing after the command was validated writes nothing, and the retry lands exactly once`` () =
    for name, failure in failures do
        let store, ns = ready ()
        let before = snapshot store
        let plan = if name = "conflicted every time" then List.replicate 3 (AtCommit, Fails failure) else [ AtCommit, Fails failure ]

        match runOn (faulty store plan) ns IssueInvoice "issue" issueDraft with
        | Choice1Of2(Error(StorageFailed _ | StillConflicted _) as e) -> Assert.Contains("Nothing was saved", (classify (match e with Error f -> f | _ -> failwith name)).Unchanged)
        | other -> failwith $"{name}: %A{other}"

        Assert.True((before = snapshot store), $"{name}: something was written")
        let landed = run store ns IssueInvoice "issue" issueDraft |> ok
        Assert.True landed.Receipt.IsSome
        Assert.Equal(snd before + 1, store.State.History.Length)
        Assert.Equal(1, (soundStore store ns).Books.Invoices.Count)

[<Fact>]
let ``a network fault while reading or committing changes nothing, and the retry lands once`` () =
    for port in [ AtRead; AtCommit ] do
        let store, ns = ready ()
        let before = snapshot store

        match runOn (faulty store [ port, Drops ]) ns IssueInvoice "issue" issueDraft with
        | Choice2Of2 ConnectionDropped -> ()
        | other -> failwith $"%A{port}: %A{other}"

        Assert.True((before = snapshot store))
        run store ns IssueInvoice "issue" issueDraft |> ok |> ignore
        Assert.Equal(snd before + 1, store.State.History.Length)
        soundStore store ns |> ignore

    // A typed read failure and an incomplete listing are refusals, never partial books.
    let store, ns = ready ()
    let before = snapshot store

    match runOn (faulty store [ AtRead, Fails(StorageFailure.ProviderFailed("timeout", true, "read timed out")) ]) ns IssueInvoice "issue" issueDraft with
    | Choice1Of2(Error(StorageFailed _)) -> ()
    | other -> failwith $"%A{other}"

    store.Arrange(InMemoryFault.ListingLimit 1)

    match run store ns IssueInvoice "issue" issueDraft with
    | Error(Untrustworthy _) -> ()
    | other -> failwith $"%A{other}"

    Assert.True((before = snapshot store))

[<Fact>]
let ``a crash after the commit landed is settled by the retry, which finds nothing left to do`` () =
    let store, ns = ready ()
    let before = snd (snapshot store)

    match runOn (faulty store [ AtCommit, LandsThenDrops ]) ns IssueInvoice "issue" issueDraft with
    | Choice2Of2 ConnectionDropped -> ()
    | other -> failwith $"%A{other}"

    Assert.Equal(before + 1, store.State.History.Length)
    let retried = run store ns IssueInvoice "issue" issueDraft |> ok
    Assert.Equal(None, retried.Receipt)
    Assert.Equal(before + 1, store.State.History.Length)
    Assert.Equal(1, (soundStore store ns).Books.Invoices.Count)

[<Fact>]
let ``a partial write left by a crashed non-atomic writer is refused, never built on`` () =
    // Only the invoice, or only its journal entry, of an issue reaches the store.
    for part in [ "/summa.invoice/"; "/summa.entry/"; "/summa.obligation/" ] do
        let store, ns = ready ()

        match runOn (faulty store [ AtCommit, WritesOnlyThenDrops part ]) ns IssueInvoice "issue" issueDraft with
        | Choice2Of2 ConnectionDropped -> ()
        | other -> failwith $"{part}: %A{other}"

        let half = snapshot store
        if (stored store ns).Problems.IsEmpty then failwith $"{part}: half-written books load without a problem"

        match run store ns RecordPayment "pay" (recordPayment ledgerContext payment) with
        | Error(Untrustworthy problems) -> Assert.NotEmpty problems
        | other -> failwith $"{part}: a command ran on half-written books: %A{other |> Result.map (fun o -> o.Attempts)}"

        Assert.True((half = snapshot store))

[<Fact>]
let ``a crash that leaves only audit events behind changes no financial record, so work goes on`` () =
    let store, ns = ready ()

    match runOn (faulty store [ AtCommit, WritesOnlyThenDrops "/summa.audit/" ]) ns IssueInvoice "issue" issueDraft with
    | Choice2Of2 ConnectionDropped -> ()
    | other -> failwith $"%A{other}"

    let books = soundStore store ns
    Assert.Empty books.Books.Invoices
    Assert.Empty books.Books.Ledger.Entries
    run store ns IssueInvoice "issue" issueDraft |> ok |> ignore
    Assert.Equal(1, (soundStore store ns).Books.Invoices.Count)

[<Fact>]
let ``the same payment event delivered ten times, through faults, records and allocates it once`` () =
    let store, ns = ready ()
    run store ns IssueInvoice "issue" issueDraft |> ok |> ignore
    let faults = [ Some InMemoryFault.OutcomeUnknownLanded; None; Some InMemoryFault.OutcomeUnknownLost; Some(InMemoryFault.RateLimited None); None ]

    let attempt key capability transition (fault: InMemoryFault option) =
        fault |> Option.iter store.Arrange
        runOn store.Provider ns capability key transition |> ignore

    for i in 0..9 do
        attempt "pay" RecordPayment (recordPayment ledgerContext payment) faults[i % faults.Length]

    for i in 0..9 do
        attempt "allocate" AllocatePayment (allocate ledgerContext allocation) faults[(i + 2) % faults.Length]

    let books = soundStore store ns
    Assert.Equal(1, books.Payments.Count)
    Assert.Equal(1, books.Allocations.Length)
    Assert.Equal(Paid, status books books.Books.Invoices["INV-001"])
    let commits = store.State.History |> List.filter (fun c -> c.Message.Contains "cmd-pay-0001" || c.Message.Contains "cmd-allocate-0001")
    Assert.Equal(2, commits.Length)

[<Fact>]
let ``two allocations racing for the same invoice: the second is decided again and refused, never merged`` () =
    let store, ns = ready ()
    run store ns IssueInvoice "issue" issueDraft |> ok |> ignore
    run store ns RecordPayment "pay-1" (recordPayment ledgerContext payment) |> ok |> ignore
    run store ns RecordPayment "pay-2" (recordPayment ledgerContext { payment with Id = "PAY-2"; Reference = "ACH-2" }) |> ok |> ignore
    let first = allocate ledgerContext allocation
    let second = allocate ledgerContext { allocation with AllocationId = "AL-2"; PaymentId = "PAY-2"; JournalEntryId = "JE-000009" }
    let raced = ref false

    // The first allocation commits between the second's read and its commit.
    let racing =
        { store.Provider with
            Commit =
                fun operation ->
                    if not raced.Value then
                        raced.Value <- true
                        run store ns AllocatePayment "allocate-1" first |> ok |> ignore

                    store.Provider.Commit operation }

    match runOn racing ns AllocatePayment "allocate-2" second with
    | Choice1Of2(Error(Rejected [ ExceedsOutstanding _ ])) -> ()
    | other -> failwith $"%A{other}"

    let books = soundStore store ns
    Assert.Equal<string list>([ "AL-1" ], books.Allocations |> List.map _.Id)
    Assert.Equal(0L, (outstanding books books.Books.Invoices["INV-001"]).Minor)

[<Fact>]
let ``delivery failing after issue leaves the invoice issued, the ledger untouched and a resend possible`` () =
    let store, ns = ready ()
    run store ns IssueInvoice "issue" issueDraft |> ok |> ignore
    let issued = soundStore store ns
    let authority = Summa.Ledger.Lifecycle.DeliveryAuthority(fun who -> who = ledgerContext.Who)
    let recipients = { To = [ "ap@abc.example" ]; Cc = []; ReplyTo = None }
    let attemptOf id retry: Summa.Ledger.Lifecycle.DeliveryRequest =
        { AttemptId = id; InvoiceId = "INV-001"; Recipients = recipients; Channel = SecureLink; Policy = LinkOnly; MessageTemplate = "invoice-email/1"; RetryOf = retry }

    let deliver id retry outcome r =
        Summa.Ledger.Lifecycle.send ledgerContext authority (attemptOf id retry) r
        |> Result.bind (Summa.Ledger.Lifecycle.recordOutcome ledgerContext id outcome (Some $"msg-{id}"))

    run store ns DeliverInvoice "deliver-1" (deliver "DL-1" None (DeliveryFailed "smtp unavailable")) |> ok |> ignore
    let failed = soundStore store ns
    Assert.True((issued.Books.Ledger.Entries = failed.Books.Ledger.Entries))
    Assert.True((issued.Books.Invoices = failed.Books.Invoices))
    Assert.Equal(Issued, status failed failed.Books.Invoices["INV-001"])
    run store ns DeliverInvoice "deliver-2" (deliver "DL-2" (Some "DL-1") Delivered) |> ok |> ignore
    let resent = soundStore store ns
    Assert.Equal(2, resent.Books.Deliveries.Count)
    Assert.True((issued.Books.Ledger.Entries = resent.Books.Ledger.Entries))

/// The workflow every generated fault plan is run against.
let private workflow: (Capability * string * (Receivables -> Result<Receivables, string>)) list =
    let boxed f r = f r |> Result.mapError (sprintf "%A")

    [ IssueInvoice, "issue", boxed issueDraft
      RecordPayment, "pay", boxed (recordPayment ledgerContext { payment with Amount = Summa.Ledger.Money.usd 700000L })
      AllocatePayment, "allocate", boxed (allocate ledgerContext allocation)
      AllocatePayment, "credit", boxed (Summa.Ledger.Credits.creditUnapplied ledgerContext receivableAccounts { CreditId = "CR-1"; PaymentId = "PAY-1"; Date = DateOnly(2026, 10, 21); JournalEntryId = "JE-CR-1" })
      ReversePayment, "reverse", boxed (Summa.Ledger.Credits.reversePayment ledgerContext receivableAccounts { PaymentId = "PAY-1"; Reason = "Bounced"; Date = DateOnly(2026, 10, 22); JournalEntryPrefix = "JE-REV-1" }) ]

let private faultMenu =
    Gen.elements
        [ None
          Some(AtCommit, Fails(StorageFailure.ProviderFailed("github-503", false, "down")))
          Some(AtCommit, Fails(StorageFailure.RateLimited(None, None)))
          Some(AtCommit, Drops)
          Some(AtCommit, LandsThenDrops)
          Some(AtRead, Drops)
          Some(AtRead, Fails(StorageFailure.ProviderFailed("timeout", true, "slow"))) ]

let private finish (store: InMemoryStore) ns (plan: (Port * Fault) option list) =
    List.zip workflow plan
    |> List.iter (fun ((capability, key, transition), fault) ->
        runOn (faulty store (Option.toList fault)) ns capability key transition |> ignore
        // Retried until it is settled, as a person or the offline queue would.
        run store ns capability key transition |> ok |> ignore)

[<Fact>]
let ``under any plan of faults, retried commands leave exactly the books a fault-free run leaves`` () =
    let clean, cleanNs = ready ()
    finish clean cleanNs (List.replicate workflow.Length None)
    let expected = soundStore clean cleanNs

    Generators.check 25 (Arb.fromGen (Gen.listOfLength workflow.Length faultMenu)) (fun plan ->
        let store, ns = ready ()
        finish store ns plan
        let books = soundStore store ns
        Assert.True((books.Payments = expected.Payments && books.Credits = expected.Credits && books.Reversals = expected.Reversals))
        Assert.True((books.Allocations = expected.Allocations && books.Books.Invoices = expected.Books.Invoices))
        Assert.True((books.Books.Ledger.Entries |> Map.map (fun _ e -> e.Lines, e.State)) = (expected.Books.Ledger.Entries |> Map.map (fun _ e -> e.Lines, e.State)))
        Assert.Equal(clean.State.History.Length, store.State.History.Length))

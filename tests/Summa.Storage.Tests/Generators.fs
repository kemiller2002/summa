/// Generators and the property runner for SUM3-042 and SUM3-043: random
/// journal entries, invoice drafts and sequences of receivables operations
/// over the test chart, so the accounting invariants are checked broadly,
/// not only on handcrafted examples.
module Summa.Storage.Tests.Generators

open System
open FsCheck
open FsCheck.FSharp
open Summa.Ledger.Money
open Summa.Ledger.Ledger
open Summa.Ledger.Invoicing
open Summa.Storage.Tests.Books

/// Runs a property over `arbitrary`, failing the test (with the seed to
/// replay it) on the first counterexample.
let check (count: int) (arbitrary: Arbitrary<'a>) (property: 'a -> unit) =
    Check.One(Config.QuickThrowOnFailure.WithMaxTest count, Prop.forAll arbitrary property)

/// An int64 in [low, high], uniformly enough for amounts.
let int64Between (low: int64) (high: int64) : Gen<int64> =
    Gen.map2 (fun (a: int) (b: int) -> low + abs ((int64 a <<< 31) ^^^ int64 b) % (high - low + 1L)) (Gen.choose (0, Int32.MaxValue)) (Gen.choose (0, Int32.MaxValue))

/// Minor units: mostly everyday amounts, sometimes very large ones.
let amount: Gen<int64> =
    Gen.frequency [ 5, int64Between 1L 100_000L; 4, int64Between 1L 100_000_000L; 1, int64Between 1L 1_000_000_000_000L ]

/// A positive total split into `parts` positive pieces that add up to it.
let split (total: int64) : Gen<int64 list> =
    gen {
        let! parts = Gen.choose (1, int (min 4L total))
        let! cuts = Gen.listOfLength (parts - 1) (int64Between 1L (max 1L (total - 1L)))
        let points = (0L :: total :: cuts) |> List.distinct |> List.sort
        return List.pairwise points |> List.map (fun (a, b) -> b - a)
    }

/// The chart with a sales-tax liability, so generated invoices can carry tax.
let taxedChart =
    addAccount ledgerContext { Id = "salestax"; Code = "2300"; Name = "Sales Tax Payable"; Type = Liability; Active = true } chart |> ok

let private postable = [ "cash"; "ar"; "equity"; "revenue"; "software"; "credits"; "deposits"; "baddebt"; "salestax" ]

let private line account side = { AccountId = account; Side = side; Memo = None; Dimensions = noDimensions }

/// A balanced draft over active accounts, dated in October 2026.
let balancedDraft: Gen<EntryDraft> =
    gen {
        let! count = Gen.choose (1, 3)
        let! debits = Gen.listOfLength count amount
        let total = List.sum debits
        let! credits = split total
        let! debitAccounts = Gen.listOfLength debits.Length (Gen.elements postable)
        let! creditAccounts = Gen.listOfLength credits.Length (Gen.elements postable)
        let! day = Gen.choose (1, 31)

        return
            { Date = DateOnly(2026, 10, day)
              Description = "generated"
              Lines =
                (List.map2 (fun a m -> line a (Debit(usd m))) debitAccounts debits)
                @ (List.map2 (fun a m -> line a (Credit(usd m))) creditAccounts credits)
              Source = "manual" }
    }

/// A draft whose debits and credits differ, including by amounts so large
/// that only exact arithmetic tells them apart.
let unbalancedDraft: Gen<EntryDraft> =
    Gen.oneof
        [ gen {
              let! draft = balancedDraft
              let! extra = amount
              return { draft with Lines = draft.Lines @ [ line "cash" (Debit(usd extra)) ] }
          }
          gen {
              // Debits of 2^64 + c, which 64-bit arithmetic wraps onto c, against a credit of c.
              let! k = int64Between 0L 1000L
              let! j = int64Between 0L 1000L
              let! c = int64Between 1L 1000L

              return
                  { Date = DateOnly(2026, 10, 2)
                    Description = "overflowing"
                    Lines =
                      [ line "cash" (Debit(usd (Int64.MaxValue - k)))
                        line "software" (Debit(usd (Int64.MaxValue - j)))
                        line "software" (Debit(usd (k + j + 2L + c)))
                        line "revenue" (Credit(usd c)) ]
                    Source = "manual" }
          } ]

let private invoiceLine (index: int) =
    gen {
        let! quantity = Gen.frequency [ 1, Gen.constant 0L; 9, int64Between 1L 200_000L ]
        let! price = Gen.frequency [ 1, int64Between 1L 100L; 8, int64Between 100L 5_000_000L; 1, int64Between 1L 50_000_000L ]
        let! discount = Gen.frequency [ 6, Gen.constant None; 3, Gen.choose (1, 10000) |> Gen.map (Percent >> Some); 1, int64Between 1L 50_000L |> Gen.map (usd >> Fixed >> Some) ]
        let! taxable = Gen.frequency [ 3, Gen.constant NotAssessed; 1, Gen.constant (Taxable "standard") ]

        return
            { draft.Lines.Head with
                Description = $"Line {index + 1}"
                QuantityThousandths = quantity
                UnitPrice = usd price
                Discount = discount
                Tax = taxable }
    }

let private adjustment =
    gen {
        let! kind = Gen.elements [ Fee; Surcharge; Tax(taxCharge "NY" "salestax"); Tax { taxCharge "VAT" "salestax" with Pricing = TaxInclusive } ]
        let! amount = int64Between 1L 100_000L
        return { Kind = kind; Label = "adjustment"; Amount = usd amount }
    }

/// An invoice draft for `customer`: lines with discounts, invoice discounts
/// and adjustments. Some are not issuable; issuing must then refuse them.
let invoiceDraft (draftId: string) (customer: string) : Gen<DraftInvoice> =
    gen {
        let! count = Gen.choose (1, 4)
        let! lines = [ 0 .. count - 1 ] |> List.map invoiceLine |> Gen.sequenceToList
        let! discounts = Gen.frequency [ 3, Gen.constant []; 1, Gen.choose (1, 3000) |> Gen.map (fun bp -> [ { Label = "Loyalty"; Rule = Percent bp; Reason = None } ]) ]
        let! adjustments = Gen.frequency [ 2, Gen.constant []; 1, Gen.listOfLength 1 adjustment; 1, Gen.listOfLength 2 adjustment ]

        return
            { draft with
                DraftId = draftId
                CustomerId = customer
                Lines = lines
                Discounts = discounts
                Adjustments = adjustments }
    }

/// The request that issues `draftId` as invoice `n`.
let issueAs (draftId: string) (n: int) (date: DateOnly) =
    { issueRequest with
        DraftId = draftId
        IssueDate = date
        InvoiceId = $"INV-{n:D3}"
        JournalEntryId = $"JE-INV-{n}"
        ObligationId = $"OBL-{n}" }

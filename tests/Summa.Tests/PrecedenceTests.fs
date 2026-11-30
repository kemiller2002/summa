/// Requirement precedence (SUM0-050, Set 0 section 0.50).
module Summa.Tests.PrecedenceTests

open Xunit
open Summa.Ledger.Precedence

let private req set violates = { Id = "SUM2-999"; Set = set; Violates = violates }

[<Fact>]
let ``a later requirement violating nothing is compliant`` () =
    Assert.Equal(Ok Compliant, evaluate (req 2 []))

[<Fact>]
let ``every named constraint stops a later requirement`` () =
    for c in allConstraints do
        match evaluate (req 3 [ c, "needs it" ]) with
        | Ok(StopAndReport [ x ]) -> Assert.Equal(c, x.Constraint)
        | other -> failwithf "expected stop for %A, got %A" c other

[<Fact>]
let ``the section names eight constraints`` () = Assert.Equal(8, allConstraints.Length)

[<Fact>]
let ``conflicts are reported in section order and de-duplicated`` () =
    let r =
        req 1 [ FinancialIntegrity, "b"; Ros, "a"; FinancialIntegrity, "again" ]
    match evaluate r with
    | Ok(StopAndReport cs) -> Assert.Equal<Constraint list>([ Ros; FinancialIntegrity ], cs |> List.map _.Constraint)
    | other -> failwithf "%A" other

[<Fact>]
let ``the report says stopped and names the constraint`` () =
    match evaluate (req 1 [ GitHubAuthoritativeStorage, "wants a database" ]) with
    | Ok(StopAndReport cs) ->
        let line = report cs |> List.exactlyOne
        Assert.Contains("GitHub authoritative storage", line)
        Assert.Contains("Stopped; no compromise chosen", line)
    | other -> failwithf "%A" other

[<Fact>]
let ``Set 0 takes precedence over later sets only`` () =
    Assert.True(takesPrecedence 0 1)
    Assert.True(takesPrecedence 0 4)
    Assert.False(takesPrecedence 1 0)
    Assert.False(takesPrecedence 2 3)
    Assert.False(takesPrecedence 0 0)

[<Fact>]
let ``Set 0 is not evaluated against itself`` () =
    Assert.Equal(Ok Compliant, evaluate (req 0 [ Sde, "x" ]))

[<Fact>]
let ``malformed input is an error not a verdict`` () =
    Assert.Equal(Error BlankRequirementId, evaluate { Id = " "; Set = 1; Violates = [] })
    Assert.Equal(Error(NegativeSet -1), evaluate (req -1 []))
    Assert.Equal(Error(BlankReason Sde), evaluate (req 1 [ Sde, "" ]))

[<Fact>]
let ``evaluation is deterministic`` () =
    let r = req 2 [ OrganizationIsolation, "cross-org read"; Sde, "skips SDE" ]
    Assert.Equal(evaluate r, evaluate r)

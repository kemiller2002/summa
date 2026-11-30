/// Requirement precedence (Set 0 section 0.50, SUM0-050).
///
/// Requirement Set 0 is foundational: later requirement sets are evaluated
/// through its constraints, and when a later requirement appears to violate
/// one the agent must stop and report the conflict rather than choose its own
/// compromise. This module is that rule as a pure function. A conflict has no
/// resolution field and the verdict offers no way to proceed, so a compromise
/// cannot be expressed. Which constraints a requirement violates is a judgement
/// the analyst declares; the rule only orders and reports.
module Summa.Ledger.Precedence

/// The constraints section 0.50 names, in its order.
type Constraint =
    | Ros
    | Sde
    | WasmKernelArchitecture
    | GitHubAuthoritativeStorage
    | OrganizationIsolation
    | ApplicationRepositoryBoundaries
    | FinancialIntegrity
    | ExplicitDomainTransitions

let allConstraints =
    [ Ros
      Sde
      WasmKernelArchitecture
      GitHubAuthoritativeStorage
      OrganizationIsolation
      ApplicationRepositoryBoundaries
      FinancialIntegrity
      ExplicitDomainTransitions ]

let constraintName (c: Constraint) =
    match c with
    | Ros -> "ROS"
    | Sde -> "SDE"
    | WasmKernelArchitecture -> "WASM-kernel architecture"
    | GitHubAuthoritativeStorage -> "GitHub authoritative storage"
    | OrganizationIsolation -> "Organization isolation"
    | ApplicationRepositoryBoundaries -> "Application repository boundaries"
    | FinancialIntegrity -> "Financial integrity"
    | ExplicitDomainTransitions -> "Explicit domain transitions"

/// Requirement set number: 0 is the foundation, 1 and later are evaluated
/// through it.
type RequirementSet = int

/// A requirement under evaluation, with the Set 0 constraints it appears to
/// require violating (declared by the analyst, with the reason for each).
type Requirement =
    { Id: string
      Set: RequirementSet
      Violates: (Constraint * string) list }

type Conflict =
    { RequirementId: string
      Constraint: Constraint
      Reason: string }

type Verdict =
    /// No Set 0 constraint is violated; the requirement may be implemented.
    | Compliant
    /// Stop and report. Carries the conflicts and nothing to proceed with.
    | StopAndReport of Conflict list

/// A malformed evaluation input (not a conflict): the rule cannot be applied.
type EvaluationError =
    | BlankRequirementId
    | BlankReason of Constraint
    | NegativeSet of RequirementSet

/// True when `winner` takes precedence over `loser` (Set 0 over any later
/// set; among later sets no precedence is defined here, so false).
let takesPrecedence (winner: RequirementSet) (loser: RequirementSet) = winner = 0 && loser > 0

let evaluate (requirement: Requirement) : Result<Verdict, EvaluationError> =
    if System.String.IsNullOrWhiteSpace requirement.Id then Error BlankRequirementId
    elif requirement.Set < 0 then Error(NegativeSet requirement.Set)
    else
        match requirement.Violates |> List.tryFind (fun (_, reason) -> System.String.IsNullOrWhiteSpace reason) with
        | Some(c, _) -> Error(BlankReason c)
        | None ->
            // Set 0 is the standard, not subject to itself: it can only be
            // changed by explicit revision of the document.
            if requirement.Set = 0 then Ok Compliant
            else
                let conflicts =
                    requirement.Violates
                    |> List.distinctBy fst
                    |> List.sortBy (fun (c, _) -> List.findIndex ((=) c) allConstraints)
                    |> List.map (fun (c, reason) ->
                        { RequirementId = requirement.Id; Constraint = c; Reason = reason })
                match conflicts with
                | [] -> Ok Compliant
                | cs -> Ok(StopAndReport cs)

/// The report an agent gives when it stops.
let report (conflicts: Conflict list) : string list =
    conflicts
    |> List.map (fun c ->
        $"{c.RequirementId} conflicts with Set 0 ({constraintName c.Constraint}): {c.Reason}. Stopped; no compromise chosen.")

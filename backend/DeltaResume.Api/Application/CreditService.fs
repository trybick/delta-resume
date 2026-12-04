namespace DeltaResume.Application

open System
open System.Threading
open System.Threading.Tasks
open Microsoft.AspNetCore.Http
open DeltaResume.Domain

type CreditStatus =
    { Remaining: int
      Total: int
      Plan: CreditPlan
      IsAuthenticated: bool
      FreeAccountTotal: int
      PassExpiresAt: DateTimeOffset option }

type CreditService(store: CreditStore, options: IdentityOptions) =

    let truncateUserAgent (ctx: HttpContext) : string option =
        let raw = ctx.Request.Headers.UserAgent.ToString()

        if String.IsNullOrWhiteSpace raw then
            None
        elif raw.Length <= 256 then
            Some raw
        else
            Some(raw.Substring(0, 256))

    // Pro wins while both entitlements are active. A run uses exactly one period;
    // the pass's expiry is unaffected by any time spent on Pro.
    let nonPassQuota (ctx: HttpContext) (identity: RequestIdentity) =
        match identity with
        | AuthenticatedUser(_, ProPlan) -> ProPlan, Identity.currentProPeriod ctx, None
        | AuthenticatedUser _ -> FreePlan, Lifetime, None
        | GuestVisitor _ -> GuestPlan, Lifetime, None

    let counters (ctx: HttpContext) (identity: RequestIdentity) period : CreditCounter list =
        match identity with
        | AuthenticatedUser(userId, _) when period <> Lifetime -> [ ByUser(userId, period) ]
        | AuthenticatedUser(userId, _) ->
            let fingerprint, _ = Identity.guestIdentifiers options ctx

            [ ByUser(userId, Lifetime)
              yield! fingerprint |> Option.map ByFingerprint |> Option.toList ]
        | GuestVisitor(fingerprint, ipHash) ->
            [ yield! fingerprint |> Option.map ByFingerprint |> Option.toList
              ByGuestIp ipHash ]

    let charge
        (ctx: HttpContext)
        (identity: RequestIdentity)
        (plan: CreditPlan)
        (period: UsagePeriod)
        (feature: CreditFeature)
        (runId: Guid option)
        : CreditCharge =
        let fingerprint, ipHash = Identity.guestIdentifiers options ctx

        { UserId =
            match identity with
            | AuthenticatedUser(userId, _) -> Some userId
            | GuestVisitor _ -> None
          Period = period
          Email = Identity.tryGetEmail ctx.User
          Plan = plan
          Feature = feature
          IpHash = ipHash
          Fingerprint = fingerprint
          UserAgent = truncateUserAgent ctx
          RunId = runId }

    let isUnlimited plan =
        options.UnlimitedGuestCredits && (plan = GuestPlan || plan = FreePlan)

    let isAuthenticated (identity: RequestIdentity) : bool =
        match identity with
        | AuthenticatedUser _ -> true
        | GuestVisitor _ -> false

    let toOutcome (usage: LlmUsage option) (durationMs: int) : CreditUsageOutcome =
        { InputTokens = usage |> Option.map _.InputTokens
          OutputTokens = usage |> Option.map _.OutputTokens
          DurationMs = durationMs }

    member _.GetStatus(ctx: HttpContext, cancellationToken: CancellationToken) : Task<CreditStatus> =
        task {
            let identity = Identity.resolve options ctx

            let counted () =
                task {
                    let plan, period, passExpiresAt = nonPassQuota ctx identity
                    let! used =
                        if isUnlimited plan then Task.FromResult(0)
                        else store.CountUsage(counters ctx identity period, cancellationToken)
                    let total = CreditPlan.creditLimit plan

                    return
                        { Remaining = max 0 (total - used)
                          Total = total
                          Plan = plan
                          IsAuthenticated = isAuthenticated identity
                          FreeAccountTotal = CreditPlan.freeAccountTotal
                          PassExpiresAt = passExpiresAt }
                }

            match identity with
            | AuthenticatedUser(userId, plan) when plan <> ProPlan ->
                let! pass = store.GetPassBalance(userId, DateTimeOffset.UtcNow, cancellationToken)

                match pass with
                | Some balance ->
                    return
                        { Remaining = balance.Remaining
                          Total = balance.Total
                          Plan = PassPlan
                          IsAuthenticated = true
                          FreeAccountTotal = CreditPlan.freeAccountTotal
                          PassExpiresAt = Some balance.ExpiresAt }
                | None -> return! counted ()
            | _ -> return! counted ()
        }

    member _.TrySpend
        (ctx: HttpContext, feature: CreditFeature, runId: Guid option, cancellationToken: CancellationToken)
        : Task<CreditSpendResult> =
        task {
            let identity = Identity.resolve options ctx

            match identity with
            | AuthenticatedUser(userId, plan) when plan <> ProPlan ->
                let! passResult =
                    store.TryRecordPassUsage(
                        userId,
                        charge ctx identity PassPlan (PassPeriod "") feature runId,
                        cancellationToken
                    )

                match passResult with
                | PassRecorded operationId -> return SpendRecorded operationId
                | PassExhausted -> return SpendExhausted
                | NoActivePass ->
                    let plan, period, _ = nonPassQuota ctx identity

                    if isUnlimited plan then
                        return SpendRecorded(OperationId.create ())
                    else
                        return!
                            store.TryRecordUsage(
                                charge ctx identity plan period feature runId,
                                counters ctx identity period,
                                CreditPlan.creditLimit plan,
                                cancellationToken
                            )
            | _ ->
                let plan, period, _ = nonPassQuota ctx identity

                if isUnlimited plan then
                    return SpendRecorded(OperationId.create ())
                else
                    return!
                        store.TryRecordUsage(
                            charge ctx identity plan period feature runId,
                            counters ctx identity period,
                            CreditPlan.creditLimit plan,
                            cancellationToken
                        )
        }

    member _.Refund(operationId: OperationId, cancellationToken: CancellationToken) : Task<unit> =
        store.MarkRefunded(operationId, cancellationToken)

    member _.RecordResumeOutcome
        (operationId: OperationId, usage: LlmUsage option, durationMs: int, cancellationToken: CancellationToken)
        : Task<unit> =
        store.RecordResumeOutcome(operationId, toOutcome usage durationMs, cancellationToken)

    member _.RecordCoverLetterOutcome
        (runId: Guid, usage: LlmUsage option, durationMs: int, cancellationToken: CancellationToken)
        : Task<unit> =
        store.RecordCoverLetterOutcome(runId, toOutcome usage durationMs, cancellationToken)

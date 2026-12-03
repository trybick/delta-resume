namespace DeltaResume.Infrastructure

open System
open System.Threading
open System.Threading.Tasks
open Dapper
open Npgsql
open DeltaResume.Application
open DeltaResume.Domain

[<CLIMutable>]
type private PassPurchaseRow =
    { SessionId: string
      UserId: string
      PurchasedAt: DateTimeOffset
      AmountMinor: int64
      Currency: string
      AnalyticsClientId: string
      AnalyticsSessionId: string
      AnalyticsSentAt: Nullable<DateTimeOffset> }

[<CLIMutable>]
type private PassCheckoutRow =
    { UserId: string
      AttemptId: string
      PriceId: string
      AmountMinor: int64
      AnalyticsClientId: string
      AnalyticsSessionId: string
      SessionId: string }

type PassCheckoutResult =
    | CheckoutReady of url: string
    | CheckoutBlocked
    | CheckoutPending
    | CheckoutUnavailable

type private CheckoutDecision =
    | Decided of PassCheckoutResult
    | Reconcile of sessionId: string * attemptId: Guid * replaceIfStale: bool
    | Create of attemptId: Guid * quote: PassCheckoutQuote * analytics: PassAnalyticsIds
    | ExpireAndBlock of sessionId: string option

type PostgresPassStore(connectionString: string) =

    let columns =
        """session_id AS "SessionId", user_id AS "UserId", purchased_at AS "PurchasedAt",
           amount_minor AS "AmountMinor", currency AS "Currency",
           analytics_client_id AS "AnalyticsClientId", analytics_session_id AS "AnalyticsSessionId",
           analytics_sent_at AS "AnalyticsSentAt" """

    let checkoutColumns =
        """user_id AS "UserId", attempt_id AS "AttemptId", price_id AS "PriceId",
           amount_minor AS "AmountMinor", analytics_client_id AS "AnalyticsClientId",
           analytics_session_id AS "AnalyticsSessionId", session_id AS "SessionId" """

    let toPurchase (row: PassPurchaseRow) : PassPurchase =
        { SessionId = row.SessionId
          UserId = row.UserId
          PurchasedAt = row.PurchasedAt
          AmountMinor = row.AmountMinor
          Currency = row.Currency
          AnalyticsClientId = Option.ofObj row.AnalyticsClientId
          AnalyticsSessionId = Option.ofObj row.AnalyticsSessionId }

    let withUserLock (userId: string) (ct: CancellationToken) (work: NpgsqlConnection -> NpgsqlTransaction -> Task<'T>) =
        task {
            use connection = new NpgsqlConnection(connectionString)
            do! connection.OpenAsync(ct)
            use! transaction = connection.BeginTransactionAsync(ct)

            let! _ =
                connection.ExecuteAsync(
                    CommandDefinition(
                        "SELECT pg_advisory_xact_lock(hashtextextended('pass-checkout:' || @UserId, 0))",
                        {| UserId = userId |},
                        transaction,
                        cancellationToken = ct
                    )
                )

            let! result = work connection transaction
            do! transaction.CommitAsync(ct)
            return result
        }

    let hasActive (connection: NpgsqlConnection) (transaction: NpgsqlTransaction) userId ct =
        connection.ExecuteScalarAsync<bool>(
            CommandDefinition(
                """
                SELECT EXISTS (
                    SELECT 1 FROM pass_purchases
                    WHERE user_id = @UserId
                      AND purchased_at <= clock_timestamp()
                      AND expires_at > clock_timestamp()
                )
                """,
                {| UserId = userId |},
                transaction,
                cancellationToken = ct
            )
        )

    let loadCheckout (connection: NpgsqlConnection) (transaction: NpgsqlTransaction) userId ct =
        task {
            let! row =
                connection.QuerySingleOrDefaultAsync<PassCheckoutRow>(
                    CommandDefinition(
                        $"SELECT {checkoutColumns} FROM pass_checkouts WHERE user_id = @UserId",
                        {| UserId = userId |},
                        transaction,
                        cancellationToken = ct
                    )
                )

            return if isNull (box row) then None else Some row
        }

    let saveAttempt
        (connection: NpgsqlConnection)
        (transaction: NpgsqlTransaction)
        userId
        (attemptId: Guid)
        (quote: PassCheckoutQuote)
        (analytics: PassAnalyticsIds)
        ct
        =
        connection.ExecuteAsync(
            CommandDefinition(
                """
                INSERT INTO pass_checkouts
                    (user_id, attempt_id, price_id, amount_minor, currency, analytics_client_id, analytics_session_id, session_id)
                VALUES
                    (@UserId, @AttemptId, @PriceId, @AmountMinor, 'USD', @ClientId, @SessionAnalytics, NULL)
                ON CONFLICT (user_id) DO UPDATE SET
                    attempt_id = EXCLUDED.attempt_id,
                    price_id = EXCLUDED.price_id,
                    amount_minor = EXCLUDED.amount_minor,
                    currency = EXCLUDED.currency,
                    analytics_client_id = EXCLUDED.analytics_client_id,
                    analytics_session_id = EXCLUDED.analytics_session_id,
                    session_id = NULL
                """,
                {| UserId = userId
                   AttemptId = attemptId.ToString("N")
                   PriceId = quote.PriceId
                   AmountMinor = quote.AmountMinor
                   ClientId = analytics.ClientId |> Option.toObj
                   SessionAnalytics = analytics.SessionId |> Option.toObj |},
                transaction,
                cancellationToken = ct
            )
        )

    let bindSession (connection: NpgsqlConnection) (transaction: NpgsqlTransaction) userId (attemptId: Guid) sessionId ct =
        connection.ExecuteAsync(
            CommandDefinition(
                """
                UPDATE pass_checkouts
                SET session_id = @SessionId
                WHERE user_id = @UserId AND attempt_id = @AttemptId
                """,
                {| UserId = userId
                   AttemptId = attemptId.ToString("N")
                   SessionId = sessionId |},
                transaction,
                cancellationToken = ct
            )
        )

    let rowQuote (row: PassCheckoutRow) : PassCheckoutQuote =
        { PriceId = row.PriceId; AmountMinor = row.AmountMinor }

    let rowAnalytics (row: PassCheckoutRow) : PassAnalyticsIds =
        { ClientId = Option.ofObj row.AnalyticsClientId
          SessionId = Option.ofObj row.AnalyticsSessionId }

    let isExpired (purchase: PassPurchase) =
        PassPurchase.expiresAt purchase <= DateTimeOffset.UtcNow

    let grantCore
        (connection: NpgsqlConnection)
        (transaction: NpgsqlTransaction)
        (purchase: PassPurchase)
        ct
        =
        task {
            let! inserted =
                connection.ExecuteAsync(
                    CommandDefinition(
                        """
                        INSERT INTO pass_purchases
                            (session_id, user_id, purchased_at, expires_at, amount_minor, currency,
                             analytics_client_id, analytics_session_id)
                        SELECT @SessionId, @UserId, @PurchasedAt, @ExpiresAt, @AmountMinor, @Currency, @ClientId, @SessionAnalytics
                        WHERE EXISTS (
                            SELECT 1 FROM pass_checkouts WHERE user_id = @UserId AND session_id = @SessionId
                        )
                        ON CONFLICT (session_id) DO NOTHING
                        """,
                        {| SessionId = purchase.SessionId
                           UserId = purchase.UserId
                           PurchasedAt = purchase.PurchasedAt
                           ExpiresAt = PassPurchase.expiresAt purchase
                           AmountMinor = purchase.AmountMinor
                           Currency = purchase.Currency
                           ClientId = purchase.AnalyticsClientId |> Option.toObj
                           SessionAnalytics = purchase.AnalyticsSessionId |> Option.toObj |},
                        transaction,
                        cancellationToken = ct
                    )
                )

            if inserted = 1 then
                return true
            else
                return!
                    connection.ExecuteScalarAsync<bool>(
                        CommandDefinition(
                            "SELECT EXISTS (SELECT 1 FROM pass_purchases WHERE session_id = @SessionId AND user_id = @UserId)",
                            {| SessionId = purchase.SessionId; UserId = purchase.UserId |},
                            transaction,
                            cancellationToken = ct
                        )
                    )
        }

    let matchesQuote (row: PassCheckoutRow) (quote: PassCheckoutQuote) =
        row.PriceId = quote.PriceId && row.AmountMinor = quote.AmountMinor

    member _.FindActive(userId: string, now: DateTimeOffset, ct: CancellationToken) =
        task {
            use connection = new NpgsqlConnection(connectionString)

            let! row =
                connection.QuerySingleOrDefaultAsync<PassPurchaseRow>(
                    CommandDefinition(
                        $"
                        SELECT {columns} FROM pass_purchases
                        WHERE user_id = @UserId AND purchased_at <= @Now AND expires_at > @Now
                        ORDER BY expires_at, session_id LIMIT 1
                        ",
                        {| UserId = userId; Now = now |},
                        cancellationToken = ct
                    )
                )

            return
                if isNull (box row) then
                    None
                else
                    Some(row.SessionId, PassPurchase.expiresAt (toPurchase row))
        }

    member _.Grant(purchase: PassPurchase, ct: CancellationToken) =
        withUserLock purchase.UserId ct (fun connection transaction -> grantCore connection transaction purchase ct)

    member _.FindPurchase(sessionId: string, userId: string, ct: CancellationToken) =
        task {
            use connection = new NpgsqlConnection(connectionString)
            let! row =
                connection.QuerySingleOrDefaultAsync<PassPurchaseRow>(
                    CommandDefinition(
                        $"SELECT {columns} FROM pass_purchases WHERE session_id = @SessionId AND user_id = @UserId",
                        {| SessionId = sessionId; UserId = userId |},
                        cancellationToken = ct
                    )
                )
            return if isNull (box row) then None else Some(toPurchase row)
        }

    member _.IsRegisteredSession(userId: string, sessionId: string, ct: CancellationToken) =
        task {
            use connection = new NpgsqlConnection(connectionString)
            return!
                connection.ExecuteScalarAsync<bool>(
                    CommandDefinition(
                        "SELECT EXISTS (SELECT 1 FROM pass_checkouts WHERE user_id = @UserId AND session_id = @SessionId)",
                        {| UserId = userId; SessionId = sessionId |},
                        cancellationToken = ct
                    )
                )
        }

    member _.RecordMismatch(sessionId: string, userId: string option, reason: string, ct: CancellationToken) =
        task {
            use connection = new NpgsqlConnection(connectionString)
            let! _ =
                connection.ExecuteAsync(
                    CommandDefinition(
                        """
                        INSERT INTO pass_mismatches (session_id, user_id, reason)
                        VALUES (@SessionId, @UserId, @Reason)
                        """,
                        {| SessionId = sessionId
                           UserId = userId |> Option.toObj
                           Reason = reason |},
                        cancellationToken = ct
                    )
                )
            return ()
        }

    member _.CountMismatches(sessionId: string, ct: CancellationToken) =
        task {
            use connection = new NpgsqlConnection(connectionString)
            return!
                connection.ExecuteScalarAsync<int>(
                    CommandDefinition(
                        "SELECT COUNT(*)::int FROM pass_mismatches WHERE session_id = @SessionId",
                        {| SessionId = sessionId |},
                        cancellationToken = ct
                    )
                )
        }

    member this.OpenCheckout
        (
            userId: string,
            isPro: bool,
            quote: PassCheckoutQuote option,
            analytics: PassAnalyticsIds,
            ops: PassCheckoutOps,
            ct: CancellationToken
        )
        =
        task {
            let newAttempt () = Guid.NewGuid()

            let parseAttempt (value: string) =
                match Guid.TryParse value with
                | true, id -> Some id
                | _ -> None

            let! decision =
                withUserLock userId ct (fun connection transaction ->
                    task {
                        let! active = hasActive connection transaction userId ct
                        let! row = loadCheckout connection transaction userId ct
                        let sessionId = row |> Option.bind (fun item -> Option.ofObj item.SessionId)
                        let attemptId = row |> Option.bind (fun item -> parseAttempt item.AttemptId)

                        if active then
                            return Decided CheckoutBlocked
                        elif isPro then
                            return ExpireAndBlock sessionId
                        else
                            match row, sessionId, attemptId, quote with
                            | Some current, Some sid, Some aid, Some requested when matchesQuote current requested ->
                                return Reconcile(sid, aid, false)
                            | Some _, Some sid, Some aid, Some _ ->
                                return Reconcile(sid, aid, true)
                            | Some current, Some sid, Some aid, None ->
                                return Reconcile(sid, aid, false)
                            | Some current, None, Some aid, Some requested when matchesQuote current requested ->
                                return Create(aid, rowQuote current, rowAnalytics current)
                            | Some _, None, _, Some requested ->
                                let attemptId = newAttempt ()
                                let! _ = saveAttempt connection transaction userId attemptId requested analytics ct
                                return Create(attemptId, requested, analytics)
                            | None, _, _, Some requested ->
                                let attemptId = newAttempt ()
                                let! _ = saveAttempt connection transaction userId attemptId requested analytics ct
                                return Create(attemptId, requested, analytics)
                            | _ -> return Decided CheckoutUnavailable
                    })

            let bindCreated (attemptId: Guid) (storedQuote: PassCheckoutQuote) (storedAnalytics: PassAnalyticsIds) =
                task {
                    let! alreadyActive =
                        withUserLock userId ct (fun connection transaction ->
                            hasActive connection transaction userId ct)

                    if alreadyActive then
                        return CheckoutBlocked
                    else
                        match! ops.Create(attemptId, storedQuote, storedAnalytics) with
                        | RetryLater -> return CheckoutUnavailable
                        | Abandoned ->
                            let! _ =
                                withUserLock userId ct (fun connection transaction ->
                                    task {
                                        let! row = loadCheckout connection transaction userId ct
                                        let stillUnbound =
                                            row
                                            |> Option.exists (fun current ->
                                                current.AttemptId = attemptId.ToString("N")
                                                && Option.ofObj current.SessionId |> Option.isNone)

                                        if stillUnbound then
                                            match quote with
                                            | Some requested ->
                                                let replacement = newAttempt ()
                                                let! _ =
                                                    saveAttempt connection transaction userId replacement requested analytics ct
                                                return ()
                                            | None -> return ()
                                        else
                                            return ()
                                    })
                            return CheckoutUnavailable
                        | Created(sessionId, url) ->
                            return!
                                withUserLock userId ct (fun connection transaction ->
                                    task {
                                        let! active = hasActive connection transaction userId ct
                                        let! row = loadCheckout connection transaction userId ct

                                        if active then
                                            return CheckoutBlocked
                                        else
                                            let! bound =
                                                bindSession connection transaction userId attemptId sessionId ct

                                            if bound = 1 then
                                                return CheckoutReady url
                                            elif
                                                row
                                                |> Option.exists (fun current -> current.SessionId = sessionId)
                                            then
                                                return CheckoutReady url
                                            else
                                                return CheckoutUnavailable
                                    })
                }

            let tryReplace (sessionId: string) (attemptId: Guid) =
                task {
                    match quote with
                    | None -> return CheckoutUnavailable
                    | Some requested ->
                        let! replacement =
                            withUserLock userId ct (fun connection transaction ->
                                task {
                                    let! active = hasActive connection transaction userId ct
                                    let! row = loadCheckout connection transaction userId ct

                                    if active then
                                        return Decided CheckoutBlocked
                                    elif
                                        row
                                        |> Option.exists (fun current ->
                                            current.AttemptId = attemptId.ToString("N")
                                            && current.SessionId = sessionId)
                                    then
                                        let next = newAttempt ()
                                        let! _ = saveAttempt connection transaction userId next requested analytics ct
                                        return Create(next, requested, analytics)
                                    else
                                        return Decided CheckoutUnavailable
                                })

                        match replacement with
                        | Decided result -> return result
                        | Create(next, storedQuote, storedAnalytics) ->
                            return! bindCreated next storedQuote storedAnalytics
                        | _ -> return CheckoutUnavailable
                }

            let fulfillPaid (purchase: PassPurchase) (sessionId: string) (attemptId: Guid) =
                task {
                    if purchase.UserId <> userId then
                        return CheckoutUnavailable
                    else
                        let! granted =
                            withUserLock userId ct (fun connection transaction ->
                                grantCore connection transaction purchase ct)

                        if not granted then
                            return CheckoutUnavailable
                        elif not (isExpired purchase) then
                            return CheckoutPending
                        else
                            return! tryReplace sessionId attemptId
                }

            let reconcile (sessionId: string) (attemptId: Guid) (replaceIfStale: bool) =
                task {
                    match! ops.Inspect sessionId with
                    | ViewPaid purchase -> return! fulfillPaid purchase sessionId attemptId
                    | ViewPendingPayment -> return CheckoutPending
                    | ViewOpen url when not replaceIfStale ->
                        return!
                            withUserLock userId ct (fun connection transaction ->
                                task {
                                    let! active = hasActive connection transaction userId ct
                                    let! row = loadCheckout connection transaction userId ct

                                    if active then
                                        return CheckoutBlocked
                                    elif
                                        row
                                        |> Option.exists (fun current ->
                                            current.AttemptId = attemptId.ToString("N")
                                            && current.SessionId = sessionId)
                                    then
                                        return CheckoutReady url
                                    else
                                        return CheckoutUnavailable
                                })
                    | ViewOpen _ ->
                        let! expired =
                            task {
                                try
                                    do! ops.Expire sessionId
                                    return true
                                with _ ->
                                    return false
                            }

                        if not expired then
                            return CheckoutUnavailable
                        else
                            match! ops.Inspect sessionId with
                            | ViewGone -> return! tryReplace sessionId attemptId
                            | ViewPaid purchase -> return! fulfillPaid purchase sessionId attemptId
                            | ViewPendingPayment -> return CheckoutPending
                            | ViewOpen _ -> return CheckoutUnavailable
                    | ViewGone -> return! tryReplace sessionId attemptId
                }

            match decision with
            | Decided result -> return result
            | ExpireAndBlock sessionId ->
                match sessionId with
                | Some id ->
                    match! ops.Inspect id with
                    | ViewPaid purchase when purchase.UserId = userId ->
                        let! _ = this.Grant(purchase, ct)
                        ()
                    | ViewOpen _ ->
                        try
                            do! ops.Expire id
                        with _ ->
                            ()
                    | _ -> ()
                | None -> ()
                return CheckoutBlocked
            | Create(attemptId, storedQuote, storedAnalytics) ->
                return! bindCreated attemptId storedQuote storedAnalytics
            | Reconcile(sessionId, attemptId, replaceIfStale) ->
                return! reconcile sessionId attemptId replaceIfStale
        }

    member _.DeliverPurchase(sessionId: string, send: PassPurchase -> Task<unit>, ct: CancellationToken) =
        task {
            use connection = new NpgsqlConnection(connectionString)
            do! connection.OpenAsync(ct)
            use! transaction = connection.BeginTransactionAsync(ct)
            let args = {| SessionId = sessionId |}
            let! row =
                connection.QuerySingleAsync<PassPurchaseRow>(
                    CommandDefinition(
                        $"SELECT {columns} FROM pass_purchases WHERE session_id = @SessionId FOR UPDATE",
                        args,
                        transaction,
                        cancellationToken = ct
                    )
                )

            if not row.AnalyticsSentAt.HasValue then
                do! send (toPurchase row)
                let! _ =
                    connection.ExecuteAsync(
                        CommandDefinition(
                            "UPDATE pass_purchases SET analytics_sent_at = now() WHERE session_id = @SessionId",
                            args,
                            transaction,
                            cancellationToken = ct
                        )
                    )
                ()

            do! transaction.CommitAsync(ct)
        }

type PostgresCreditStore(connectionString: string) =

    let passes = PostgresPassStore(connectionString)

    let lockKey (counter: CreditCounter) : string =
        match counter with
        | ByUser(userId, period) -> sprintf "user:%s:%s" userId (UsagePeriod.toString period)
        | ByFingerprint fingerprint -> sprintf "fp:%s" fingerprint
        | ByGuestIp ipHash -> sprintf "ip:%s" ipHash

    let countCommand (counter: CreditCounter) (transaction: NpgsqlTransaction) (cancellationToken: CancellationToken) =
        let condition, value, period =
            match counter with
            | ByUser(userId, period) -> "user_id = @Value", userId, period
            | ByFingerprint fingerprint -> "fingerprint = @Value", fingerprint, Lifetime
            | ByGuestIp ipHash -> "ip_hash = @Value AND user_id IS NULL", ipHash, Lifetime

        CommandDefinition(
            $"SELECT COUNT(*)::int FROM credit_usage WHERE {condition} AND period = @Period AND status = @Status",
            {| Value = value
               Period = UsagePeriod.toString period
               Status = CreditUsageStatus.RecordedValue |},
            transaction,
            cancellationToken = cancellationToken
        )

    let maxUsage
        (connection: NpgsqlConnection)
        (transaction: NpgsqlTransaction)
        (counters: CreditCounter list)
        (cancellationToken: CancellationToken)
        : Task<int> =
        task {
            let mutable used = 0

            for counter in counters do
                let! count = connection.ExecuteScalarAsync<int>(countCommand counter transaction cancellationToken)
                used <- max used count

            return used
        }

    interface CreditStore with

        member _.FindActivePass(userId, now, cancellationToken) =
            passes.FindActive(userId, now, cancellationToken)

        member _.CountUsage(counters: CreditCounter list, cancellationToken: CancellationToken) : Task<int> =
            task {
                use connection = new NpgsqlConnection(connectionString)
                do! connection.OpenAsync(cancellationToken)
                return! maxUsage connection null counters cancellationToken
            }

        member _.TryRecordUsage
            (charge: CreditCharge, counters: CreditCounter list, creditLimit: int, cancellationToken: CancellationToken)
            : Task<CreditSpendResult> =
            task {
                use connection = new NpgsqlConnection(connectionString)
                do! connection.OpenAsync(cancellationToken)
                let! transactionValue = connection.BeginTransactionAsync(cancellationToken)
                use transaction = transactionValue

                for key in counters |> List.map lockKey |> List.distinct |> List.sort do
                    let! _ =
                        connection.ExecuteAsync(
                            CommandDefinition(
                                "SELECT pg_advisory_xact_lock(hashtextextended(@LockKey, 0))",
                                {| LockKey = key |},
                                transaction,
                                cancellationToken = cancellationToken
                            )
                        )

                    ()

                let! used = maxUsage connection transaction counters cancellationToken
                let! validPeriod =
                    match charge.Period with
                    | PassPeriod sessionId ->
                        connection.ExecuteScalarAsync<bool>(
                            CommandDefinition(
                                """
                                SELECT EXISTS (
                                    SELECT 1 FROM pass_purchases WHERE session_id = @SessionId AND user_id = @UserId
                                    AND purchased_at <= clock_timestamp() AND expires_at > clock_timestamp()
                                )
                                """,
                                {| SessionId = sessionId; UserId = charge.UserId |> Option.toObj |},
                                transaction,
                                cancellationToken = cancellationToken
                            )
                        )
                    | _ -> Task.FromResult(true)

                if not validPeriod || used >= creditLimit then
                    do! transaction.RollbackAsync(cancellationToken)
                    return SpendExhausted
                else
                    let operationId = OperationId.create ()

                    let! _ =
                        connection.ExecuteAsync(
                            CommandDefinition(
                                """
                                INSERT INTO credit_usage
                                    (id, user_id, email, plan, period, feature, status,
                                     ip_hash, fingerprint, user_agent, run_id, used_at)
                                VALUES
                                    (@Id, @UserId, @Email, @Plan, @Period, @Feature, @Status,
                                     @IpHash, @Fingerprint, @UserAgent, @RunId, @UsedAt)
                                """,
                                {| Id = OperationId.value operationId
                                   UserId = charge.UserId |> Option.toObj
                                   Email = charge.Email |> Option.toObj
                                   Plan = CreditPlan.toString charge.Plan
                                   Period = UsagePeriod.toString charge.Period
                                   Feature = CreditFeature.toString charge.Feature
                                   Status = CreditUsageStatus.RecordedValue
                                   IpHash = charge.IpHash
                                   Fingerprint = charge.Fingerprint |> Option.toObj
                                   UserAgent = charge.UserAgent |> Option.toObj
                                   RunId = charge.RunId |> Option.toNullable
                                   UsedAt = DateTimeOffset.UtcNow |},
                                transaction,
                                cancellationToken = cancellationToken
                            )
                        )

                    do! transaction.CommitAsync(cancellationToken)
                    return SpendRecorded operationId
            }

        member _.MarkRefunded
            (operationId: OperationId, cancellationToken: CancellationToken)
            : Task<unit> =
            task {
                use connection = new NpgsqlConnection(connectionString)
                do! connection.OpenAsync(cancellationToken)

                let! _ =
                    connection.ExecuteAsync(
                        CommandDefinition(
                            """
                            UPDATE credit_usage
                            SET status = @RefundedStatus
                            WHERE id = @OperationId
                              AND status = @RecordedStatus
                            """,
                            {| OperationId = OperationId.value operationId
                               RefundedStatus = CreditUsageStatus.RefundedValue
                               RecordedStatus = CreditUsageStatus.RecordedValue |},
                            cancellationToken = cancellationToken
                        )
                    )

                return ()
            }

        member _.RecordResumeOutcome
            (operationId: OperationId, outcome: CreditUsageOutcome, cancellationToken: CancellationToken)
            : Task<unit> =
            task {
                use connection = new NpgsqlConnection(connectionString)
                do! connection.OpenAsync(cancellationToken)

                let! _ =
                    connection.ExecuteAsync(
                        CommandDefinition(
                            """
                            UPDATE credit_usage
                            SET resume_input_tokens = @InputTokens,
                                resume_output_tokens = @OutputTokens,
                                resume_duration_ms = @DurationMs
                            WHERE id = @OperationId
                            """,
                            {| OperationId = OperationId.value operationId
                               InputTokens = outcome.InputTokens |> Option.toNullable
                               OutputTokens = outcome.OutputTokens |> Option.toNullable
                               DurationMs = outcome.DurationMs |},
                            cancellationToken = cancellationToken
                        )
                    )

                return ()
            }

        member _.RecordCoverLetterOutcome
            (runId: Guid, outcome: CreditUsageOutcome, cancellationToken: CancellationToken)
            : Task<unit> =
            task {
                use connection = new NpgsqlConnection(connectionString)
                do! connection.OpenAsync(cancellationToken)

                let! _ =
                    connection.ExecuteAsync(
                        CommandDefinition(
                            """
                            UPDATE credit_usage
                            SET cover_letter_input_tokens = @InputTokens,
                                cover_letter_output_tokens = @OutputTokens,
                                cover_letter_duration_ms = @DurationMs
                            WHERE run_id = @RunId
                            """,
                            {| RunId = runId
                               InputTokens = outcome.InputTokens |> Option.toNullable
                               OutputTokens = outcome.OutputTokens |> Option.toNullable
                               DurationMs = outcome.DurationMs |},
                            cancellationToken = cancellationToken
                        )
                    )

                return ()
            }

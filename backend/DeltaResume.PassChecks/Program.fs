open System
open System.IO
open System.Net
open System.Net.Http
open System.Security.Claims
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open DeltaResume.Api
open DeltaResume.Application
open DeltaResume.Infrastructure
open Giraffe
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Primitives

let assertEqual expected actual =
    if expected <> actual then failwithf "Expected %A, got %A" expected actual

let context userId pro azp =
    let claims =
        [ Claim("sub", userId)
          Claim("pla", if pro then "u:pro" else "")
          match azp with
          | Some party -> Claim("azp", party)
          | None -> () ]

    let ctx = DefaultHttpContext()
    ctx.User <- ClaimsPrincipal(ClaimsIdentity(claims, "test"))
    ctx

let webhookSecret = "local-webhook-test"
let quote = { PriceId = "price_pass"; AmountMinor = 2400L }
let noAnalytics = { ClientId = None; SessionId = None }
let appOrigin = "https://deltaresume.com"

module PriorPass =
    let view status payment hasCharge =
        match status, payment, hasCharge with
        | "open", _, _ -> "open"
        | "complete", "unpaid", _ -> "pending"
        | "complete", "paid", true -> "paid"
        | "complete", "paid", false -> "paid"
        | "expired", _, _ -> "gone"
        | "404", _, _ -> "gone"
        | _ -> "gone"

    let wouldReplace view = view = "gone"

    let wouldRotateUnboundAttempt quoteChanged createAbandoned = quoteChanged || createAbandoned

    let paidAt eventCreated completedAt chargeCreated now =
        [ eventCreated; completedAt; chargeCreated ]
        |> List.tryPick id
        |> Option.defaultValue now

let sign (body: byte array) (at: DateTimeOffset) =
    let timestamp = string (at.ToUnixTimeSeconds())
    let signed = Array.append (Encoding.ASCII.GetBytes(timestamp + ".")) body
    let hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes webhookSecret, signed) |> Convert.ToHexString
    $"t={timestamp},v1={hash}"

let ops inspect create expire : PassCheckoutOps =
    { Inspect = inspect
      Create = create
      Expire = expire }

let openCheckout (store: PostgresPassStore) userId isPro sessionOps ct =
    store.OpenCheckout(userId, isPro, Some quote, noAnalytics, appOrigin, sessionOps, ct)

let created sessionId : PassCreateResult =
    Created(sessionId, "https://checkout.stripe.com/c/pay/" + sessionId)

let webhookChecks (purchase: PassPurchase) =
    let deliveryAt = purchase.PurchasedAt.AddMinutes(15.)
    let payload state marker =
        JsonSerializer.SerializeToUtf8Bytes(
            {| ``type`` = "checkout.session.completed"
               created = deliveryAt.ToUnixTimeSeconds()
               data =
                {| ``object`` =
                    {| ``object`` = "checkout.session"
                       id = purchase.SessionId
                       status = "complete"
                       mode = "payment"
                       created = purchase.PurchasedAt.AddHours(-12.).ToUnixTimeSeconds()
                       payment_method_types = [| "card" |]
                       payment_status = state
                       amount_total = purchase.AmountMinor
                       currency = "usd"
                       metadata =
                        {| delta_resume_product = marker
                           delta_resume_user_id = purchase.UserId |} |} |} |}
        )
    let marker = "delta-resume-30-day-pass-v1"
    let read body signature = StripePass.readWebhook deliveryAt webhookSecret signature body
    let body = payload "paid" marker
    let signature = sign body deliveryAt
    assertEqual (Paid(purchase.SessionId, purchase.UserId)) (read body signature)
    assertEqual Invalid (read (payload "unpaid" marker) signature)
    assertEqual Invalid (read body (sign body purchase.PurchasedAt))
    for ignored in [ payload "unpaid" marker; payload "paid" "unrelated" ] do
        assertEqual Ignore (read ignored (sign ignored deliveryAt))
    body

let chargeExtra (purchase: PassPurchase) =
    let paid = purchase.PurchasedAt.ToUnixTimeSeconds()
    $""","payment_intent":{{"object":"payment_intent","latest_charge":{{"object":"charge","created":{paid}}}}}"""

let paidSessionJson (purchase: PassPurchase) =
    let created = purchase.PurchasedAt.AddHours(-12.).ToUnixTimeSeconds()
    $"""{{"object":"checkout.session","id":"{purchase.SessionId}","status":"complete","mode":"payment","created":{created},"payment_method_types":["card"],"payment_status":"paid","amount_total":{purchase.AmountMinor},"currency":"usd","url":"https://checkout.stripe.com/c/pay/{purchase.SessionId}","metadata":{{"delta_resume_product":"delta-resume-30-day-pass-v1","delta_resume_user_id":"{purchase.UserId}"}}{chargeExtra purchase}}}"""

let checkoutViewChecks (purchase: PassPurchase) =
    let session status payment extra =
        let created = purchase.PurchasedAt.AddHours(-12.).ToUnixTimeSeconds()
        let paid = purchase.PurchasedAt.ToUnixTimeSeconds()
        let json =
            $"""{{"object":"checkout.session","id":"{purchase.SessionId}","status":"{status}","mode":"payment","created":{created},"completed_at":{paid},"status_transitions":{{"paid_at":{paid}}},"payment_method_types":["card"],"payment_status":"{payment}","amount_total":{purchase.AmountMinor},"currency":"usd","url":"https://checkout.stripe.com/c/pay/{purchase.SessionId}","metadata":{{"delta_resume_product":"delta-resume-30-day-pass-v1","delta_resume_user_id":"{purchase.UserId}"}}{extra}}}"""
        use document = JsonDocument.Parse(json)
        StripePass.checkoutView DateTimeOffset.UtcNow document.RootElement

    let eventCreated = purchase.PurchasedAt.AddMinutes(15.).ToUnixTimeSeconds()
    let chargeCreated = purchase.PurchasedAt.ToUnixTimeSeconds()
    let now = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
    assertEqual eventCreated (PriorPass.paidAt (Some eventCreated) None None now)
    assertEqual true (chargeCreated <> eventCreated)

    use noCharge = JsonDocument.Parse((paidSessionJson purchase).Replace(chargeExtra purchase, ""))
    assertEqual None (StripePass.paidPurchase DateTimeOffset.UtcNow noCharge.RootElement)

    match session "open" "unpaid" "" with
    | ViewOpen url -> assertEqual ("https://checkout.stripe.com/c/pay/" + purchase.SessionId) url
    | other -> failwithf "Expected open checkout, got %A" other

    assertEqual ViewUnknown (session "complete" "paid" "")
    match session "complete" "paid" (chargeExtra purchase) with
    | ViewPaid paid ->
        assertEqual purchase paid
        assertEqual purchase.PurchasedAt paid.PurchasedAt
    | other -> failwithf "Expected paid session from Charge.created, got %A" other

    assertEqual ViewPendingPayment (session "complete" "unpaid" "")
    assertEqual ViewExpired (session "expired" "unpaid" "")
    assertEqual ViewUnknown (session "complete" "paid" "")
    assertEqual "gone" (PriorPass.view "404" "unpaid" false)
    assertEqual true (PriorPass.wouldReplace (PriorPass.view "404" "unpaid" false))
    assertEqual true (PriorPass.wouldReplace (PriorPass.view "expired" "unpaid" false))

let checkStripeClientFixtures (purchase: PassPurchase) =
    task {
        use rateLimited =
            { new HttpMessageHandler() with
                member _.SendAsync(_, _) =
                    task { return new HttpResponseMessage(HttpStatusCode.TooManyRequests) } }

        use missing =
            { new HttpMessageHandler() with
                member _.SendAsync(_, _) =
                    task { return new HttpResponseMessage(HttpStatusCode.NotFound) } }

        use paid =
            { new HttpMessageHandler() with
                member _.SendAsync(_, _) =
                    task {
                        return
                            new HttpResponseMessage(
                                HttpStatusCode.OK,
                                Content = new StringContent(paidSessionJson purchase, Encoding.UTF8, "application/json")
                            )
                    } }

        let client (handler: HttpMessageHandler) =
            StripePassClient(
                { new IHttpClientFactory with
                    member _.CreateClient(_) =
                        new HttpClient(handler, false, BaseAddress = Uri("https://api.stripe.com/v1/")) },
                Some
                    { SecretKey = "sk_test_pass"
                      PriceId = "price_pass"
                      AppOrigin = Uri appOrigin },
                None
            )

        let ct = CancellationToken.None
        let! rateLimitedCreate =
            (client rateLimited).CreateCheckout("user_rate", quote, noAnalytics, appOrigin, Guid.NewGuid(), ct)
        assertEqual RetryLater rateLimitedCreate

        let! missingView = (client missing).InspectCheckout(purchase.SessionId, ct)
        assertEqual ViewUnknown missingView
        assertEqual true (PriorPass.wouldReplace (PriorPass.view "404" "unpaid" false))

        match! (client paid).InspectCheckout(purchase.SessionId, ct) with
        | ViewPaid paidPurchase ->
            assertEqual purchase paidPurchase
            assertEqual purchase.PurchasedAt paidPurchase.PurchasedAt
        | other -> failwithf "Expected inspect to use Charge.created, got %A" other
    }

let checkWebhookDelivery (store: PostgresPassStore) (purchase: PassPurchase) =
    task {
        checkoutViewChecks purchase
        let body = webhookChecks purchase
        let ct = CancellationToken.None
        let create _ = Task.FromResult(created purchase.SessionId)
        let! _ =
            openCheckout store purchase.UserId false (ops (fun _ -> Task.FromResult ViewUnknown) create (fun _ -> Task.FromResult())) ct
        let mutable deliveries = 0
        use analyticsTransport =
            { new HttpMessageHandler() with
                member _.SendAsync(request, cancellationToken) =
                    task {
                        assertEqual "/mp/collect" request.RequestUri.AbsolutePath
                        let! payload = request.Content.ReadAsStringAsync(cancellationToken)
                        use document = JsonDocument.Parse(payload)
                        let event = document.RootElement.GetProperty("events")[0]
                        assertEqual "purchase" (event.GetProperty("name").GetString())
                        let parameters = event.GetProperty "params"
                        assertEqual purchase.SessionId (parameters.GetProperty("transaction_id").GetString())
                        assertEqual "USD" (parameters.GetProperty("currency").GetString())
                        assertEqual (decimal purchase.AmountMinor / 100M) (parameters.GetProperty("value").GetDecimal())
                        assertEqual true (parameters.GetProperty("unattributed").GetBoolean())
                        deliveries <- deliveries + 1
                        return new HttpResponseMessage(if deliveries = 1 then HttpStatusCode.ServiceUnavailable else HttpStatusCode.NoContent)
                    } }
        use stripeTransport =
            { new HttpMessageHandler() with
                member _.SendAsync(request, _) =
                    task {
                        let sessionId =
                            request.RequestUri.AbsolutePath.Split('/')
                            |> Array.last
                        let inspected =
                            if sessionId = purchase.SessionId then
                                purchase
                            else
                                { purchase with
                                    SessionId = sessionId
                                    UserId = purchase.UserId + "_other" }
                        return
                            new HttpResponseMessage(
                                HttpStatusCode.OK,
                                Content = new StringContent(paidSessionJson inspected, Encoding.UTF8, "application/json")
                            )
                    } }
        let factory =
            { new IHttpClientFactory with
                member _.CreateClient(name) =
                    if name = "stripe-pass" then
                        new HttpClient(stripeTransport, false, BaseAddress = Uri("https://api.stripe.com/v1/"))
                    else
                        new HttpClient(analyticsTransport, false, BaseAddress = Uri("https://example.test/")) }
        let services = ServiceCollection()
        services.AddGiraffe() |> ignore
        services.AddLogging() |> ignore
        services.AddSingleton<PostgresPassStore>(store) |> ignore
        services.AddSingleton<PassWebhookOptions>({ SigningSecret = Some webhookSecret }) |> ignore
        services.AddSingleton<StripePassClient>(StripePassClient(factory, None, Some "sk_test_pass")) |> ignore
        services.AddSingleton<PassAnalyticsClient>(
            PassAnalyticsClient(factory, Some { MeasurementId = "G-TEST"; ApiSecret = "local-analytics-test" })
        ) |> ignore
        use provider = services.BuildServiceProvider()

        let deliver signature =
            task {
                let ctx = DefaultHttpContext(RequestServices = provider)
                use requestBody = new MemoryStream(body)
                use responseBody = new MemoryStream()
                ctx.Request.Body <- requestBody
                ctx.Response.Body <- responseBody
                ctx.Request.Headers["Stripe-Signature"] <- StringValues(signature: string)
                let! _ = PassHandlers.webhook (Some >> Task.FromResult) ctx
                return ctx.Response.StatusCode
            }

        let! invalid = deliver "invalid"
        assertEqual 400 invalid
        let! before = store.FindPurchase(purchase.SessionId, purchase.UserId, ct)
        assertEqual None before
        let signature = sign body DateTimeOffset.UtcNow
        let! first = deliver signature
        assertEqual 204 first
        let! after = store.FindPurchase(purchase.SessionId, purchase.UserId, ct)
        assertEqual (Some purchase) after
        let priorClock = purchase.PurchasedAt.AddMinutes(15.)
        assertEqual true (after.Value.PurchasedAt <> priorClock)
        assertEqual purchase.PurchasedAt after.Value.PurchasedAt
        let! retries = [| for _ in 1..3 -> deliver signature |] |> Task.WhenAll
        assertEqual [| 204; 204; 204 |] retries
        assertEqual 2 deliveries

        let unregistered =
            { purchase with
                SessionId = purchase.SessionId + "x"
                UserId = purchase.UserId + "_other" }
        let foreignBody = webhookChecks unregistered
        let foreignSignature = sign foreignBody DateTimeOffset.UtcNow
        let ctx = DefaultHttpContext(RequestServices = provider)
        use requestBody = new MemoryStream(foreignBody)
        use responseBody = new MemoryStream()
        ctx.Request.Body <- requestBody
        ctx.Response.Body <- responseBody
        ctx.Request.Headers["Stripe-Signature"] <- StringValues(foreignSignature: string)
        let! _ = PassHandlers.webhook (Some >> Task.FromResult) ctx
        assertEqual 204 ctx.Response.StatusCode
        let! missing = store.FindPurchase(unregistered.SessionId, unregistered.UserId, ct)
        assertEqual None missing
        let! mismatches = store.CountMismatches(unregistered.SessionId, ct)
        assertEqual 1 mismatches
    }

[<EntryPoint>]
let main _ =
    let connection = Environment.GetEnvironmentVariable "PASS_TEST_DATABASE"
    if String.IsNullOrWhiteSpace connection then
        failwith "Set PASS_TEST_DATABASE to an Npgsql connection string for a disposable database."

    assertEqual true (Identity.isPersonalProPlan "u:pro")
    assertEqual true (Identity.isPersonalProPlan "u:pro,o:enterprise")
    assertEqual false (Identity.isPersonalProPlan "org:pro")
    assertEqual false (Identity.isPersonalProPlan "user_pro")
    assertEqual true (Identity.authorizedPartyIsAllowed None [ "https://deltaresume.com" ])
    assertEqual true (Identity.authorizedPartyIsAllowed (Some "https://deltaresume.com") [ "https://deltaresume.com" ])
    assertEqual false (Identity.authorizedPartyIsAllowed (Some "https://evil.example") [ "https://deltaresume.com" ])

    let envFrom (pairs: (string * string) list) =
        let map = Map.ofList pairs
        PassConfiguration.fromValues (fun name -> Map.tryFind name map)

    let empty = envFrom []
    assertEqual None empty.Selling
    assertEqual None empty.WebhookSecret
    assertEqual [] empty.Warnings

    let originOnly = envFrom [ "PASS_APP_ORIGIN", "https://deltaresume.com" ]
    assertEqual None originOnly.Selling
    assertEqual true (originOnly.Warnings.Length > 0)

    let partialGa = envFrom [ "GA4_MEASUREMENT_ID", "G-TEST" ]
    assertEqual None partialGa.Analytics
    assertEqual true (partialGa.Warnings.Length > 0)

    let sellingNoGa =
        envFrom
            [ "STRIPE_SECRET_KEY", "sk_test_x"
              "STRIPE_PASS_PRICE_ID", "price_pass"
              "PASS_APP_ORIGIN", "https://deltaresume.com" ]
    assertEqual true sellingNoGa.Selling.IsSome
    assertEqual None sellingNoGa.Analytics
    assertEqual [] sellingNoGa.Warnings

    let fulfillOnly =
        envFrom [ "STRIPE_SECRET_KEY", "sk_test_x"; "STRIPE_PASS_WEBHOOK_SECRET", "whsec_x" ]
    assertEqual None fulfillOnly.Selling
    assertEqual (Some "whsec_x") fulfillOnly.WebhookSecret
    assertEqual (Some "sk_test_x") fulfillOnly.StripeSecret

    Schema.init connection
    let run =
        task {
            let ct = CancellationToken.None
            let passes = PostgresPassStore(connection)
            let store = PostgresCreditStore(connection) :> CreditStore
            let options =
                { IpHashSalt = "disposable-pass-checks"
                  TrustForwardedHeaders = false
                  UnlimitedGuestCredits = false
                  AuthorizedParties = [ "https://deltaresume.com" ] }
            let credits = CreditService(store, options)
            let user = "test_" + Guid.NewGuid().ToString("N")
            let free = context user false None
            let pro = context user true (Some "https://deltaresume.com")
            let wrongOrigin = context user true (Some "https://evil.example")
            assertEqual false (Identity.authorizedPartyIsAllowed (Identity.tryGetAuthorizedParty wrongOrigin.User) options.AuthorizedParties)
            assertEqual true (Identity.authorizedPartyIsAllowed (Identity.tryGetAuthorizedParty pro.User) options.AuthorizedParties)
            let purchase =
                { SessionId = "cs_test_" + Guid.NewGuid().ToString("N")
                  UserId = user
                  PurchasedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                  AmountMinor = 2400L
                  Currency = "USD"
                  AnalyticsClientId = None
                  AnalyticsSessionId = None }

            do! checkStripeClientFixtures purchase
            do! checkWebhookDelivery passes { purchase with SessionId = purchase.SessionId + "webhook"; UserId = user + "_webhook" }

            let mutable creations = 0
            let create sessionId _ =
                task {
                    creations <- creations + 1
                    return created sessionId
                }
            let inspectOpen url _ = Task.FromResult(ViewOpen url)
            let noneExpire _ = Task.FromResult()

            let! first =
                openCheckout passes user false (ops (fun _ -> Task.FromResult ViewUnknown) (create purchase.SessionId) noneExpire) ct
            match first with
            | CheckoutReady _ -> ()
            | other -> failwithf "Expected ready, got %A" other

            let! reused =
                [| for _ in 1..4 ->
                    openCheckout
                        passes
                        user
                        false
                        (ops (inspectOpen "https://checkout.stripe.com/c/pay/reuse") (create (purchase.SessionId + "b")) noneExpire)
                        ct |]
                |> Task.WhenAll
            assertEqual (Array.create 4 (CheckoutReady "https://checkout.stripe.com/c/pay/reuse")) reused
            assertEqual 1 creations

            let raceUser = user + "_race"
            let racePurchase =
                { purchase with SessionId = purchase.SessionId + "race"; UserId = raceUser }
            let! _ =
                openCheckout
                    passes
                    racePurchase.UserId
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) (create racePurchase.SessionId) noneExpire)
                    ct
            let grantFinished = new ManualResetEventSlim(false)
            let startInspect sessionId =
                task {
                    assertEqual racePurchase.SessionId sessionId
                    let _grant =
                        Task.Run(fun () ->
                            try
                                passes.Grant(racePurchase, ct).GetAwaiter().GetResult() |> ignore
                            finally
                                grantFinished.Set())
                    if not (grantFinished.Wait(TimeSpan.FromSeconds 10.)) then
                        failwith "Grant did not finish while OpenCheckout was inspecting"
                    return ViewOpen "https://checkout.stripe.com/c/pay/race"
                }
            let raceCreate _ =
                task {
                    failwith "Grant interleaved with checkout must not create a second session"
                    return Abandoned
                }
            let! raced =
                openCheckout passes racePurchase.UserId false (ops startInspect raceCreate noneExpire) ct
            match raced with
            | CheckoutBlocked -> ()
            | other -> failwithf "Expected blocked after grant-during-inspect, got %A" other
            let! granted = passes.Grant(racePurchase, ct)
            assertEqual true granted
            let! activeRace = passes.FindActive(raceUser, DateTimeOffset.UtcNow, ct)
            match activeRace with
            | Some(sessionId, _) -> assertEqual racePurchase.SessionId sessionId
            | None -> failwith "Expected the original pass after the checkout/grant race"

            let recoveryUser = user + "_recover"
            let recovery =
                { purchase with SessionId = purchase.SessionId + "recover"; UserId = recoveryUser }
            let! _ =
                openCheckout
                    passes
                    recoveryUser
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) (create recovery.SessionId) noneExpire)
                    ct
            let! missed = passes.FindPurchase(recovery.SessionId, recoveryUser, ct)
            assertEqual None missed
            let! recovered =
                openCheckout
                    passes
                    recoveryUser
                    false
                    (ops (fun _ -> Task.FromResult(ViewPaid recovery)) (create (recovery.SessionId + "new")) noneExpire)
                    ct
            match recovered with
            | CheckoutPending -> ()
            | other -> failwithf "Expected pending after paid-session recovery, got %A" other
            let! recoveredPurchase = passes.FindPurchase(recovery.SessionId, recoveryUser, ct)
            assertEqual (Some recovery) recoveredPurchase

            let delayedUser = user + "_delay"
            let delayed =
                { purchase with SessionId = purchase.SessionId + "delay"; UserId = delayedUser }
            let! _ =
                openCheckout
                    passes
                    delayedUser
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) (create delayed.SessionId) noneExpire)
                    ct
            let! racedFulfill =
                [| passes.Grant(delayed, ct)
                   task {
                       let! result =
                           openCheckout
                               passes
                               delayedUser
                               false
                               (ops (fun _ -> Task.FromResult(ViewPaid delayed)) (create (delayed.SessionId + "x")) noneExpire)
                               ct
                       return result = CheckoutPending || result = CheckoutBlocked
                   }
                   passes.Grant(delayed, ct) |]
                |> Task.WhenAll
            assertEqual [| true; true; true |] racedFulfill
            let! delayedPurchase = passes.FindPurchase(delayed.SessionId, delayedUser, ct)
            assertEqual (Some delayed) delayedPurchase

            let failUser = user + "_fail"
            let mutable failedCreates = 0
            let failAttempts = ResizeArray<Guid>()
            let failThenCreate (attemptId: Guid, _: PassCheckoutQuote, _: PassAnalyticsIds, _: string) =
                task {
                    failedCreates <- failedCreates + 1
                    failAttempts.Add attemptId
                    if failedCreates = 1 then return Abandoned
                    else
                        return
                            Created(
                                "cs_test_" + attemptId.ToString("N").Substring(0, 24),
                                "https://checkout.stripe.com/c/pay/retry"
                            )
                }
            assertEqual true (PriorPass.wouldRotateUnboundAttempt false true)
            let! failed =
                openCheckout passes failUser false (ops (fun _ -> Task.FromResult ViewUnknown) failThenCreate noneExpire) ct
            match failed with
            | CheckoutUnavailable -> ()
            | other -> failwithf "Expected unavailable after cached create failure, got %A" other
            let! retried =
                openCheckout passes failUser false (ops (fun _ -> Task.FromResult ViewUnknown) failThenCreate noneExpire) ct
            match retried with
            | CheckoutReady "https://checkout.stripe.com/c/pay/retry" -> ()
            | other -> failwithf "Expected retry of the same attempt after create failure, got %A" other
            assertEqual 2 failedCreates
            assertEqual failAttempts[0] failAttempts[1]

            let retryUser = user + "_retry"
            let retrySession = purchase.SessionId + "retry"
            let mutable retryCreates = 0
            let retryAttempts = ResizeArray<Guid>()
            let retryOrigins = ResizeArray<string>()
            let retrySameAttempt (attemptId, storedQuote, _, storedOrigin) =
                task {
                    retryCreates <- retryCreates + 1
                    retryAttempts.Add attemptId
                    retryOrigins.Add storedOrigin
                    assertEqual quote storedQuote
                    if retryCreates = 1 then return RetryLater
                    else return created retrySession
                }
            let! lost =
                openCheckout passes retryUser false (ops (fun _ -> Task.FromResult ViewUnknown) retrySameAttempt noneExpire) ct
            match lost with
            | CheckoutUnavailable -> ()
            | other -> failwithf "Expected unavailable after lost create response, got %A" other
            assertEqual true (PriorPass.wouldRotateUnboundAttempt true false)
            let! recoveredAttempt =
                passes.OpenCheckout(
                    retryUser,
                    false,
                    Some { quote with AmountMinor = 2900L },
                    noAnalytics,
                    "https://changed.example",
                    ops (fun _ -> Task.FromResult ViewUnknown) retrySameAttempt noneExpire,
                    ct
                )
            match recoveredAttempt with
            | CheckoutReady url -> assertEqual ("https://checkout.stripe.com/c/pay/" + retrySession) url
            | other -> failwithf "Expected same-attempt recovery, got %A" other
            assertEqual 2 retryCreates
            assertEqual retryAttempts[0] retryAttempts[1]
            assertEqual appOrigin retryOrigins[1]
            let! retryGranted = passes.Grant({ purchase with SessionId = retrySession; UserId = retryUser }, ct)
            assertEqual true retryGranted

            let offerDownUser = user + "_offerdown"
            let offerDownSession = purchase.SessionId + "offerdown"
            let mutable offerDownCreates = 0
            let offerDownCreate _ =
                task {
                    offerDownCreates <- offerDownCreates + 1
                    if offerDownCreates = 1 then return RetryLater
                    else return created offerDownSession
                }
            let! _ =
                openCheckout
                    passes
                    offerDownUser
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) offerDownCreate noneExpire)
                    ct
            let! recoveredWithoutOffer =
                passes.OpenCheckout(
                    offerDownUser,
                    false,
                    None,
                    noAnalytics,
                    "https://changed.example",
                    ops (fun _ -> Task.FromResult ViewUnknown) offerDownCreate noneExpire,
                    ct
                )
            match recoveredWithoutOffer with
            | CheckoutReady url -> assertEqual ("https://checkout.stripe.com/c/pay/" + offerDownSession) url
            | other -> failwithf "Expected stored-attempt replay while the live offer is down, got %A" other
            assertEqual 2 offerDownCreates
            let! offerDownGrant = passes.Grant({ purchase with SessionId = offerDownSession; UserId = offerDownUser }, ct)
            assertEqual true offerDownGrant

            let unboundUser = user + "_unbound"
            let unboundSession = purchase.SessionId + "unbound"
            let enteredCreate = new ManualResetEventSlim(false)
            let releaseCreate = new ManualResetEventSlim(false)
            let mutable unboundCreates = 0
            let racingAttempts = ResizeArray<Guid>()
            let racingCreate (attemptId, _, _, _) =
                task {
                    let i = Interlocked.Increment(&unboundCreates)
                    lock racingAttempts (fun () -> racingAttempts.Add attemptId)
                    if i = 1 then
                        enteredCreate.Set()
                        if not (releaseCreate.Wait(TimeSpan.FromSeconds 10.)) then
                            failwith "Timed out waiting to finish the first Stripe create"
                        return created unboundSession
                    elif i = 2 then return Abandoned
                    else return failwith "must not open another Stripe checkout for the same attempt"
                }
            let! _ =
                openCheckout
                    passes
                    unboundUser
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) (fun _ -> Task.FromResult RetryLater) noneExpire)
                    ct
            let firstCreate = openCheckout passes unboundUser false (ops (fun _ -> Task.FromResult ViewUnknown) racingCreate noneExpire) ct
            if not (enteredCreate.Wait(TimeSpan.FromSeconds 10.)) then
                failwith "First create did not start"
            let! concurrent =
                openCheckout passes unboundUser false (ops (fun _ -> Task.FromResult ViewUnknown) racingCreate noneExpire) ct
            releaseCreate.Set()
            let! unboundResult = firstCreate
            match unboundResult with
            | CheckoutReady url -> assertEqual ("https://checkout.stripe.com/c/pay/" + unboundSession) url
            | other -> failwithf "Expected the first create to bind, got %A" other
            assertEqual CheckoutUnavailable concurrent
            assertEqual 2 unboundCreates
            assertEqual racingAttempts[0] racingAttempts[1]
            let! leaked = passes.IsRegisteredSession(unboundUser, unboundSession, ct)
            assertEqual true leaked
            let! rebound =
                openCheckout
                    passes
                    unboundUser
                    false
                    (ops
                        (fun _ -> Task.FromResult(ViewOpen ("https://checkout.stripe.com/c/pay/" + unboundSession)))
                        (fun _ -> failwith "must not create while a session is already bound")
                        noneExpire)
                    ct
            match rebound with
            | CheckoutReady url -> assertEqual ("https://checkout.stripe.com/c/pay/" + unboundSession) url
            | other -> failwithf "Expected to keep the bound session, got %A" other
            let! unboundGrant = passes.Grant({ purchase with SessionId = unboundSession; UserId = unboundUser }, ct)
            assertEqual true unboundGrant

            let staleUser = user + "_stale"
            let staleSession = purchase.SessionId + "stale"
            let mutable expired = 0
            let! _ =
                openCheckout
                    passes
                    staleUser
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) (create staleSession) noneExpire)
                    ct
            let! stale =
                passes.OpenCheckout(
                    staleUser,
                    false,
                    Some { quote with AmountMinor = 2900L },
                    noAnalytics,
                    appOrigin,
                    ops
                        (fun _ -> Task.FromResult(ViewOpen "https://checkout.stripe.com/c/pay/old"))
                        (fun _ -> failwith "must not requote an open session")
                        (fun _ -> task { expired <- expired + 1 }),
                    ct
                )
            match stale with
            | CheckoutReady url -> assertEqual "https://checkout.stripe.com/c/pay/old" url
            | other -> failwithf "Expected to keep the open session across a quote change, got %A" other
            assertEqual 0 expired
            let! oldAfterRequote = passes.IsRegisteredSession(staleUser, staleSession, ct)
            assertEqual true oldAfterRequote

            let unknownUser = user + "_unknown"
            let unknownSession = purchase.SessionId + "unknown"
            let mutable unknownCreates = 0
            let! _ =
                openCheckout
                    passes
                    unknownUser
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) (create unknownSession) noneExpire)
                    ct
            assertEqual true (PriorPass.wouldReplace (PriorPass.view "404" "unpaid" false))
            let! unknownRequote =
                passes.OpenCheckout(
                    unknownUser,
                    false,
                    Some { quote with AmountMinor = 2900L },
                    noAnalytics,
                    appOrigin,
                    ops
                        (fun _ -> Task.FromResult ViewUnknown)
                        (fun _ -> task { unknownCreates <- unknownCreates + 1; return created (unknownSession + "x") })
                        (fun _ -> failwith "must not expire an unknown session"),
                    ct
                )
            assertEqual CheckoutUnavailable unknownRequote
            assertEqual 0 unknownCreates
            let! unknownBound = passes.IsRegisteredSession(unknownUser, unknownSession, ct)
            assertEqual true unknownBound
            let! unknownGrant = passes.Grant({ purchase with SessionId = unknownSession; UserId = unknownUser }, ct)
            assertEqual true unknownGrant

            let expiredSessionUser = user + "_expiredsession"
            let expiredSession = purchase.SessionId + "expiredsession"
            let replacementSession = purchase.SessionId + "replacement"
            let! _ =
                openCheckout
                    passes
                    expiredSessionUser
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) (create expiredSession) noneExpire)
                    ct
            let! replacedExpired =
                passes.OpenCheckout(
                    expiredSessionUser,
                    false,
                    Some quote,
                    noAnalytics,
                    appOrigin,
                    ops
                        (fun _ -> Task.FromResult ViewExpired)
                        (create replacementSession)
                        (fun _ -> failwith "verified expiry does not need a second expire call"),
                    ct
                )
            match replacedExpired with
            | CheckoutReady url -> assertEqual ("https://checkout.stripe.com/c/pay/" + replacementSession) url
            | other -> failwithf "Expected a new checkout after Stripe expiry, got %A" other
            let! oldExpiredGone = passes.IsRegisteredSession(expiredSessionUser, expiredSession, ct)
            assertEqual false oldExpiredGone
            let! replacementBound = passes.IsRegisteredSession(expiredSessionUser, replacementSession, ct)
            assertEqual true replacementBound

            let paidRequoteUser = user + "_paidrequote"
            let paidRequote = { purchase with SessionId = purchase.SessionId + "paidrequote"; UserId = paidRequoteUser }
            let mutable paidRequoteCreates = 0
            let! _ =
                openCheckout
                    passes
                    paidRequoteUser
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) (create paidRequote.SessionId) noneExpire)
                    ct
            let! paidDuringExpire =
                passes.OpenCheckout(
                    paidRequoteUser,
                    false,
                    Some { quote with AmountMinor = 2900L },
                    noAnalytics,
                    appOrigin,
                    ops
                        (fun _ -> Task.FromResult(ViewPaid paidRequote))
                        (fun _ -> task { paidRequoteCreates <- paidRequoteCreates + 1; return created (paidRequote.SessionId + "x") })
                        noneExpire,
                    ct
                )
            match paidDuringExpire with
            | CheckoutPending -> ()
            | other -> failwithf "Expected to keep the paid session during requote, got %A" other
            assertEqual 0 paidRequoteCreates
            let! keptPaid = passes.FindPurchase(paidRequote.SessionId, paidRequoteUser, ct)
            assertEqual (Some paidRequote) keptPaid

            let outageUser = user + "_expireoutage"
            let outageSession = purchase.SessionId + "outage"
            let! _ =
                openCheckout
                    passes
                    outageUser
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) (create outageSession) noneExpire)
                    ct
            let! outage =
                passes.OpenCheckout(
                    outageUser,
                    false,
                    Some { quote with AmountMinor = 2900L },
                    noAnalytics,
                    appOrigin,
                    ops
                        (fun _ -> Task.FromResult(ViewOpen "https://checkout.stripe.com/c/pay/outage"))
                        (fun _ -> failwith "must not create while the previous session is still open")
                        (fun _ -> failwith "must not expire an open session to requote"),
                    ct
                )
            match outage with
            | CheckoutReady url -> assertEqual "https://checkout.stripe.com/c/pay/outage" url
            | other -> failwithf "Expected to keep the open session during an expire outage, got %A" other
            let! stillBound = passes.IsRegisteredSession(outageUser, outageSession, ct)
            assertEqual true stillBound

            let buyAgainUser = user + "_buyagain"
            let oldPass =
                { purchase with
                    SessionId = purchase.SessionId + "buyagain"
                    UserId = buyAgainUser
                    PurchasedAt = purchase.PurchasedAt.AddDays(-31.) }
            let newPassSession = purchase.SessionId + "buyagain2"
            let! _ =
                openCheckout
                    passes
                    buyAgainUser
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) (create oldPass.SessionId) noneExpire)
                    ct
            let! grantedOld = passes.Grant(oldPass, ct)
            assertEqual true grantedOld
            let! activeOld = passes.FindActive(buyAgainUser, DateTimeOffset.UtcNow, ct)
            assertEqual None activeOld
            let! buyAgain =
                openCheckout
                    passes
                    buyAgainUser
                    false
                    (ops (fun _ -> Task.FromResult(ViewPaid oldPass)) (create newPassSession) noneExpire)
                    ct
            match buyAgain with
            | CheckoutReady url -> assertEqual ("https://checkout.stripe.com/c/pay/" + newPassSession) url
            | other -> failwithf "Expected a new checkout after the pass expired, got %A" other
            let! oldReceipt = passes.FindPurchase(oldPass.SessionId, buyAgainUser, ct)
            assertEqual (Some oldPass) oldReceipt
            let! newRegistered = passes.IsRegisteredSession(buyAgainUser, newPassSession, ct)
            assertEqual true newRegistered

            let proUser = user + "_proexpire"
            let mutable proExpired = 0
            let! _ =
                openCheckout
                    passes
                    proUser
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) (create (purchase.SessionId + "pro")) noneExpire)
                    ct
            let! blockedPro =
                openCheckout
                    passes
                    proUser
                    true
                    (ops
                        (fun _ -> Task.FromResult(ViewOpen "https://checkout.stripe.com/c/pay/pro"))
                        (create (purchase.SessionId + "pro2"))
                        (fun _ -> task { proExpired <- proExpired + 1 }))
                    ct
            assertEqual CheckoutBlocked blockedPro
            assertEqual 1 proExpired

            let check ctx plan remaining =
                task {
                    let! status = credits.GetStatus(ctx, ct)
                    assertEqual (plan, remaining) (status.Plan, status.Remaining)
                }

            do! check free FreePlan 4
            let! _ = credits.TrySpend(free, Tailor, None, ct)
            let! mismatchedAccount = passes.Grant({ purchase with UserId = "another-user" }, ct)
            assertEqual false mismatchedAccount
            let! grants =
                [| for _ in 1..3 -> passes.Grant(purchase, ct) |]
                |> Task.WhenAll
            assertEqual [| true; true; true |] grants
            let! retry = passes.Grant({ purchase with PurchasedAt = purchase.PurchasedAt.AddDays(-40.) }, ct)
            assertEqual true retry
            let! blocked =
                openCheckout
                    passes
                    user
                    false
                    (ops (fun _ -> Task.FromResult ViewUnknown) (create (purchase.SessionId + "extra")) noneExpire)
                    ct
            assertEqual CheckoutBlocked blocked
            let! ownerReceipt = passes.FindPurchase(purchase.SessionId, user, ct)
            assertEqual (Some purchase) ownerReceipt
            let! otherReceipt = passes.FindPurchase(purchase.SessionId, "another-user", ct)
            assertEqual None otherReceipt
            let! before = passes.FindActive(user, purchase.PurchasedAt.AddSeconds(-1.), ct)
            let! start = passes.FindActive(user, purchase.PurchasedAt, ct)
            let! last = passes.FindActive(user, (PassPurchase.expiresAt purchase).AddSeconds(-1.), ct)
            let! endOfPass = passes.FindActive(user, PassPurchase.expiresAt purchase, ct)
            assertEqual (None, Some purchase.SessionId, Some purchase.SessionId, None)
                (before |> Option.map fst, start |> Option.map fst, last |> Option.map fst, endOfPass |> Option.map fst)

            do! check free PassPlan 100
            do! check pro ProPlan 100
            let! _ = credits.TrySpend(pro, Tailor, None, ct)
            do! check pro ProPlan 99
            do! check free PassPlan 100
            let! spends =
                [| for _ in 1..102 -> credits.TrySpend(free, Tailor, None, ct) |]
                |> Task.WhenAll

            let recorded = spends |> Array.choose (function SpendRecorded id -> Some id | SpendExhausted -> None)
            assertEqual 100 recorded.Length
            do! check free PassPlan 0
            do! check pro ProPlan 99
            do! credits.Refund(recorded[0], ct)
            do! check free PassPlan 1
            let! exhausted =
                let expiredPurchase =
                    { purchase with
                        SessionId = purchase.SessionId + "old"
                        UserId = user + "_old"
                        PurchasedAt = purchase.PurchasedAt.AddDays(-30.) }
                task {
                    let! _ =
                        openCheckout
                            passes
                            expiredPurchase.UserId
                            false
                            (ops (fun _ -> Task.FromResult ViewUnknown) (create expiredPurchase.SessionId) noneExpire)
                            ct
                    let! granted = passes.Grant(expiredPurchase, ct)
                    assertEqual true granted
                    do! check (context expiredPurchase.UserId false None) FreePlan 4
                    let period = PassPeriod expiredPurchase.SessionId
                    let charge =
                        { UserId = Some expiredPurchase.UserId; Period = period; Email = None; Plan = PassPlan; Feature = Tailor
                          IpHash = "test"; Fingerprint = None; UserAgent = None; RunId = None }
                    return! store.TryRecordUsage(charge, [ ByUser(expiredPurchase.UserId, period) ], 100, ct)
                }
            assertEqual SpendExhausted exhausted

            printfn "Pass checks passed: one live session until Stripe is definitive, replayed creates, Charge.created clock on webhook and inspect, recovery, config, auth claims, cap, Pro overlap."
        }
    run.GetAwaiter().GetResult()
    0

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
open Npgsql
open DeltaResume.Api
open DeltaResume.Application
open DeltaResume.Domain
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
let priceId = "price_pass"
let appOrigin = Uri "https://deltaresume.com"

let sign (body: byte array) (at: DateTimeOffset) =
    let timestamp = string (at.ToUnixTimeSeconds())
    let signed = Array.append (Encoding.ASCII.GetBytes(timestamp + ".")) body
    let hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes webhookSecret, signed) |> Convert.ToHexString
    $"t={timestamp},v1={hash}"

let selling =
    { SecretKey = "sk_test_pass"
      PriceId = priceId
      AppOrigin = appOrigin }

let fulfillment =
    { SecretKey = selling.SecretKey
      PriceId = selling.PriceId }

let chargeExtra (purchase: PassPurchase) =
    let paid = purchase.PurchasedAt.ToUnixTimeSeconds()
    $""","payment_intent":{{"object":"payment_intent","latest_charge":{{"object":"charge","created":{paid}}}}}"""

let paidSessionJson (purchase: PassPurchase) =
    let created = purchase.PurchasedAt.AddHours(-12.).ToUnixTimeSeconds()
    $"""{{"object":"checkout.session","id":"{purchase.SessionId}","status":"complete","mode":"payment","created":{created},"client_reference_id":"{purchase.UserId}","payment_method_types":["card"],"payment_status":"paid","amount_total":{purchase.AmountMinor},"currency":"usd","url":"https://checkout.stripe.com/c/pay/{purchase.SessionId}","metadata":{{"delta_resume_product":"delta-resume-30-day-pass-v1","delta_resume_user_id":"{purchase.UserId}","delta_resume_price_id":"{priceId}"}}{chargeExtra purchase}}}"""

let completedEventJson (purchase: PassPurchase) (eventCreated: DateTimeOffset) =
    JsonSerializer.SerializeToUtf8Bytes(
        {| ``type`` = "checkout.session.completed"
           created = eventCreated.ToUnixTimeSeconds()
           data =
            {| ``object`` =
                {| ``object`` = "checkout.session"
                   id = purchase.SessionId
                   status = "complete"
                   mode = "payment"
                   payment_status = "paid"
                   metadata =
                    {| delta_resume_product = "delta-resume-30-day-pass-v1"
                       delta_resume_user_id = purchase.UserId |} |} |} |}
    )

let stripeClient (handler: HttpMessageHandler) (sellingOptions: StripePassOptions option) (fulfillmentOptions: PassFulfillmentOptions option) =
    StripePassClient(
        { new IHttpClientFactory with
            member _.CreateClient(_) =
                new HttpClient(handler, false, BaseAddress = Uri("https://api.stripe.com/v1/")) },
        sellingOptions,
        fulfillmentOptions
    )

let paidStripeClient handler = stripeClient handler (Some selling) (Some fulfillment)

let webhookServices (store: PostgresPassStore) (stripeHandler: HttpMessageHandler) (analyticsHandler: HttpMessageHandler) =
    let factory =
        { new IHttpClientFactory with
            member _.CreateClient(name) =
                if name = "stripe-pass" then
                    new HttpClient(stripeHandler, false, BaseAddress = Uri("https://api.stripe.com/v1/"))
                else
                    new HttpClient(analyticsHandler, false, BaseAddress = Uri("https://example.test/")) }

    let services = ServiceCollection()
    services.AddGiraffe() |> ignore
    services.AddLogging() |> ignore
    services.AddSingleton<PostgresPassStore>(store) |> ignore
    services.AddSingleton<PassWebhookOptions>({ SigningSecret = Some webhookSecret }) |> ignore
    services.AddSingleton<StripePassClient>(StripePassClient(factory, Some selling, Some fulfillment)) |> ignore
    services.AddSingleton<PassAnalyticsClient>(
        PassAnalyticsClient(factory, Some { MeasurementId = "G-TEST"; ApiSecret = "local-analytics-test" })
    )
    |> ignore
    services.BuildServiceProvider()

let postWebhook (provider: IServiceProvider) (body: byte array) (signature: string) =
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

let passHandlerServices
    (store: PostgresPassStore)
    (stripeHandler: HttpMessageHandler)
    (sellingOptions: StripePassOptions option)
    (fulfillmentOptions: PassFulfillmentOptions option)
    =
    let factory =
        { new IHttpClientFactory with
            member _.CreateClient(_) =
                new HttpClient(stripeHandler, false, BaseAddress = Uri("https://api.stripe.com/v1/")) }

    let services = ServiceCollection()
    services.AddGiraffe() |> ignore
    services.AddLogging() |> ignore
    services.AddSingleton<PostgresPassStore>(store) |> ignore
    services.AddSingleton<IdentityOptions>(
        { IpHashSalt = "disposable-pass-checks"
          TrustForwardedHeaders = false
          UnlimitedGuestCredits = false
          AuthorizedParties = [ "https://deltaresume.com" ] }
    )
    |> ignore
    services.AddSingleton<StripePassClient>(StripePassClient(factory, sellingOptions, fulfillmentOptions)) |> ignore
    services.BuildServiceProvider()

let invokePass handler (provider: IServiceProvider) userId pro =
    task {
        let ctx = DefaultHttpContext(RequestServices = provider)
        ctx.User <- (context userId pro None).User
        use responseBody = new MemoryStream()
        ctx.Response.Body <- responseBody
        let! _ = handler (Some >> Task.FromResult) ctx
        return ctx.Response.StatusCode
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

    let sellingNoWebhook =
        envFrom
            [ "STRIPE_SECRET_KEY", "sk_test_x"
              "STRIPE_PASS_PRICE_ID", "price_pass"
              "PASS_APP_ORIGIN", "https://deltaresume.com" ]
    assertEqual None sellingNoWebhook.Selling
    assertEqual true sellingNoWebhook.Fulfillment.IsSome
    assertEqual None sellingNoWebhook.Analytics
    assertEqual true (sellingNoWebhook.Warnings.Length > 0)

    let sellingReady =
        envFrom
            [ "STRIPE_SECRET_KEY", "sk_test_x"
              "STRIPE_PASS_PRICE_ID", "price_pass"
              "PASS_APP_ORIGIN", "https://deltaresume.com"
              "STRIPE_PASS_WEBHOOK_SECRET", "whsec_x" ]
    assertEqual true sellingReady.Selling.IsSome
    assertEqual true sellingReady.Fulfillment.IsSome
    assertEqual [] sellingReady.Warnings

    let fulfillPrice =
        envFrom [ "STRIPE_SECRET_KEY", "sk_test_x"; "STRIPE_PASS_PRICE_ID", "price_pass" ]
    assertEqual None fulfillPrice.Selling
    assertEqual true fulfillPrice.Fulfillment.IsSome
    assertEqual [] fulfillPrice.Warnings

    let fulfillOnly =
        envFrom [ "STRIPE_SECRET_KEY", "sk_test_x"; "STRIPE_PASS_WEBHOOK_SECRET", "whsec_x" ]
    assertEqual None fulfillOnly.Selling
    assertEqual None fulfillOnly.Fulfillment
    assertEqual (Some "whsec_x") fulfillOnly.WebhookSecret
    assertEqual (Some "sk_test_x") fulfillOnly.StripeSecret

    assertEqual (StripePass.idempotencyKey "user" 1L) (StripePass.idempotencyKey "user" 1L)
    assertEqual true (StripePass.idempotencyKey "user" 1L <> StripePass.idempotencyKey "user" 2L)
    assertEqual true (StripePass.idempotencyKey "user" 1L <> StripePass.idempotencyKey "other" 1L)
    assertEqual 900L StripePass.IdempotencyBucketSeconds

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
            let purchase =
                { SessionId = "cs_test_" + Guid.NewGuid().ToString("N")
                  UserId = user
                  PurchasedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                  AmountMinor = 2400L
                  Currency = "USD"
                  AnalyticsClientId = None
                  AnalyticsSessionId = None }

            use noChargeDoc = JsonDocument.Parse((paidSessionJson purchase).Replace(chargeExtra purchase, ""))
            assertEqual None (StripePass.paidPurchase DateTimeOffset.UtcNow priceId noChargeDoc.RootElement)
            use paidDoc = JsonDocument.Parse(paidSessionJson purchase)
            match StripePass.paidPurchase DateTimeOffset.UtcNow priceId paidDoc.RootElement with
            | Some paid ->
                assertEqual purchase paid
                assertEqual purchase.PurchasedAt paid.PurchasedAt
            | None -> failwith "Expected Charge.created to authorize the grant"

            use wrongPrice = JsonDocument.Parse((paidSessionJson purchase).Replace(priceId, "price_other"))
            assertEqual None (StripePass.paidPurchase DateTimeOffset.UtcNow priceId wrongPrice.RootElement)

            let eventAt = purchase.PurchasedAt.AddMinutes(15.)
            let body = completedEventJson purchase eventAt
            assertEqual (Paid(purchase.SessionId, purchase.UserId)) (StripePass.readWebhook eventAt webhookSecret (sign body eventAt) body)
            assertEqual Invalid (StripePass.readWebhook eventAt webhookSecret "invalid" body)

            let mutable capturedKey = ""
            use createTransport =
                { new HttpMessageHandler() with
                    member _.SendAsync(request, _) =
                        task {
                            capturedKey <- request.Headers.GetValues("Idempotency-Key") |> Seq.head
                            let sessionId = "cs_test_" + Guid.NewGuid().ToString("N").Substring(0, 24)
                            let json =
                                $"""{{"id":"{sessionId}","url":"https://checkout.stripe.com/c/pay/{sessionId}"}}"""
                            return
                                new HttpResponseMessage(
                                    HttpStatusCode.OK,
                                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                                )
                        } }
            let createClient = paidStripeClient createTransport
            match! createClient.CreateCheckout(user, ct) with
            | Created(sessionId, url) ->
                assertEqual true (StripePass.isSessionId sessionId)
                assertEqual ("https://checkout.stripe.com/c/pay/" + sessionId) url
                assertEqual capturedKey (StripePass.idempotencyKey user (StripePass.idempotencyBucket DateTimeOffset.UtcNow))
            | other -> failwithf "Expected a checkout URL, got %A" other

            let webhookUser = user + "_webhook"
            let webhookPurchase =
                { purchase with SessionId = purchase.SessionId + "wh"; UserId = webhookUser }
            let mutable deliveries = 0
            let gaHold = new ManualResetEventSlim(false)
            use analyticsHold =
                { new HttpMessageHandler() with
                    member _.SendAsync(request, cancellationToken) =
                        task {
                            assertEqual "/mp/collect" request.RequestUri.AbsolutePath
                            let! payload = request.Content.ReadAsStringAsync(cancellationToken)
                            use document = JsonDocument.Parse(payload)
                            let event = document.RootElement.GetProperty("events")[0]
                            let parameters = event.GetProperty "params"
                            assertEqual webhookPurchase.SessionId (parameters.GetProperty("transaction_id").GetString())
                            assertEqual JsonValueKind.Null (parameters.GetProperty("session_id").ValueKind)
                            deliveries <- deliveries + 1
                            if not (gaHold.Wait(TimeSpan.FromSeconds 10.)) then
                                failwith "GA was awaited by the webhook"
                            return new HttpResponseMessage(HttpStatusCode.NoContent)
                        } }
            use stripePaid =
                { new HttpMessageHandler() with
                    member _.SendAsync(request, _) =
                        task {
                            let sessionId = request.RequestUri.AbsolutePath.Split('/') |> Array.last
                            let inspected = { webhookPurchase with SessionId = sessionId }
                            return
                                new HttpResponseMessage(
                                    HttpStatusCode.OK,
                                    Content = new StringContent(paidSessionJson inspected, Encoding.UTF8, "application/json")
                                )
                        } }
            use provider = webhookServices passes stripePaid analyticsHold
            let webhookBody = completedEventJson webhookPurchase DateTimeOffset.UtcNow
            let webhookSignature = sign webhookBody DateTimeOffset.UtcNow
            let! invalid = postWebhook provider webhookBody "invalid"
            assertEqual 400 invalid
            let! before = passes.FindPurchase(webhookPurchase.SessionId, webhookUser, ct)
            assertEqual None before
            let started = DateTimeOffset.UtcNow
            let! first = postWebhook provider webhookBody webhookSignature
            let elapsed = DateTimeOffset.UtcNow - started
            assertEqual 204 first
            assertEqual true (elapsed.TotalSeconds < 2.0)
            let! after = passes.FindPurchase(webhookPurchase.SessionId, webhookUser, ct)
            assertEqual (Some webhookPurchase) after
            assertEqual true (after.Value.PurchasedAt <> webhookPurchase.PurchasedAt.AddMinutes(15.))
            let! duplicates = [| for _ in 1..3 -> postWebhook provider webhookBody webhookSignature |] |> Task.WhenAll
            assertEqual [| 204; 204; 204 |] duplicates
            gaHold.Set()
            let deadline = DateTimeOffset.UtcNow.AddSeconds 5.0
            while deliveries = 0 && DateTimeOffset.UtcNow < deadline do
                do! Task.Delay 50
            assertEqual 1 deliveries

            let foreign =
                { webhookPurchase with
                    SessionId = webhookPurchase.SessionId + "x"
                    UserId = webhookUser + "_other" }
            let foreignBody = completedEventJson foreign DateTimeOffset.UtcNow
            let! foreignStatus = postWebhook provider foreignBody (sign foreignBody DateTimeOffset.UtcNow)
            assertEqual 204 foreignStatus
            let! missing = passes.FindPurchase(foreign.SessionId, foreign.UserId, ct)
            assertEqual None missing
            let! mismatches = passes.CountMismatches(foreign.SessionId, ct)
            assertEqual 1 mismatches

            let recoveryUser = user + "_recover"
            let recovery =
                { purchase with SessionId = purchase.SessionId + "recover"; UserId = recoveryUser }
            use recoveryStripe =
                { new HttpMessageHandler() with
                    member _.SendAsync(_, _) =
                        task {
                            return
                                new HttpResponseMessage(
                                    HttpStatusCode.OK,
                                    Content = new StringContent(paidSessionJson recovery, Encoding.UTF8, "application/json")
                                )
                        } }
            match! (paidStripeClient recoveryStripe).InspectPaid(recovery.SessionId, ct) with
            | Some paid ->
                assertEqual recovery paid
                let! granted = passes.Grant(paid, ct)
                assertEqual true granted
                let! saved = passes.FindPurchase(recovery.SessionId, recoveryUser, ct)
                assertEqual (Some recovery) saved
                assertEqual recovery.PurchasedAt saved.Value.PurchasedAt
            | None -> failwith "Recovery must grant from the retrieved Stripe session"

            let bothUser = user + "_both"
            let both =
                { purchase with SessionId = purchase.SessionId + "both"; UserId = bothUser }
            use bothStripe =
                { new HttpMessageHandler() with
                    member _.SendAsync(_, _) =
                        task {
                            return
                                new HttpResponseMessage(
                                    HttpStatusCode.OK,
                                    Content = new StringContent(paidSessionJson both, Encoding.UTF8, "application/json")
                                )
                        } }
            use silentGa =
                { new HttpMessageHandler() with
                    member _.SendAsync(_, _) =
                        task { return new HttpResponseMessage(HttpStatusCode.NoContent) } }
            use bothProvider = webhookServices passes bothStripe silentGa
            let bothBody = completedEventJson both DateTimeOffset.UtcNow
            let! webhookGranted = postWebhook bothProvider bothBody (sign bothBody DateTimeOffset.UtcNow)
            assertEqual 204 webhookGranted
            match! (paidStripeClient bothStripe).InspectPaid(both.SessionId, ct) with
            | Some paid ->
                let! recovered = passes.Grant(paid, ct)
                assertEqual true recovered
                let! saved = passes.FindPurchase(both.SessionId, bothUser, ct)
                assertEqual (Some both) saved
                assertEqual paid.PurchasedAt saved.Value.PurchasedAt
                assertEqual both.PurchasedAt paid.PurchasedAt
            | None -> failwith "Webhook and recovery must share Charge.created"

            let expiredUser = user + "_expired"
            let oldPass =
                { purchase with
                    SessionId = purchase.SessionId + "old"
                    UserId = expiredUser
                    PurchasedAt = purchase.PurchasedAt.AddDays(-31.) }
            let newPass =
                { purchase with
                    SessionId = purchase.SessionId + "new"
                    UserId = expiredUser }
            let! grantedOld = passes.Grant(oldPass, ct)
            assertEqual true grantedOld
            let! activeOld = passes.FindActive(expiredUser, DateTimeOffset.UtcNow, ct)
            assertEqual None activeOld
            let! grantedNew = passes.Grant(newPass, ct)
            assertEqual true grantedNew
            let! activeNew = passes.FindActive(expiredUser, DateTimeOffset.UtcNow, ct)
            match activeNew with
            | Some(sessionId, _) -> assertEqual newPass.SessionId sessionId
            | None -> failwith "Expired users can repurchase at the same price"
            let! keptOld = passes.FindPurchase(oldPass.SessionId, expiredUser, ct)
            assertEqual (Some oldPass) keptOld

            let check ctx plan remaining =
                task {
                    let! status = credits.GetStatus(ctx, ct)
                    assertEqual (plan, remaining) (status.Plan, status.Remaining)
                }

            let checkPass ctx remaining total =
                task {
                    let! status = credits.GetStatus(ctx, ct)
                    assertEqual (PassPlan, remaining, total) (status.Plan, status.Remaining, status.Total)
                    assertEqual true status.PassExpiresAt.IsSome
                }

            do! check free FreePlan 4
            let! _ = credits.TrySpend(free, Tailor, None, ct)
            let! grants = [| for _ in 1..3 -> passes.Grant(purchase, ct) |] |> Task.WhenAll
            assertEqual [| true; true; true |] grants
            let! mismatchedAccount = passes.Grant({ purchase with UserId = "another-user" }, ct)
            assertEqual false mismatchedAccount
            let! ownerReceipt = passes.FindPurchase(purchase.SessionId, user, ct)
            assertEqual (Some purchase) ownerReceipt
            let! otherReceipt = passes.FindPurchase(purchase.SessionId, "another-user", ct)
            assertEqual None otherReceipt
            let! beforeWindow = passes.FindActive(user, purchase.PurchasedAt.AddSeconds(-1.), ct)
            let! start = passes.FindActive(user, purchase.PurchasedAt, ct)
            let! last = passes.FindActive(user, (PassPurchase.expiresAt purchase).AddSeconds(-1.), ct)
            let! endOfPass = passes.FindActive(user, PassPurchase.expiresAt purchase, ct)
            assertEqual (None, Some purchase.SessionId, Some purchase.SessionId, None)
                (beforeWindow |> Option.map fst, start |> Option.map fst, last |> Option.map fst, endOfPass |> Option.map fst)

            do! check free PassPlan 100
            do! check pro ProPlan 100
            let! _ = credits.TrySpend(pro, Tailor, None, ct)
            do! check pro ProPlan 99
            do! check free PassPlan 100
            let! spends = [| for _ in 1..102 -> credits.TrySpend(free, Tailor, None, ct) |] |> Task.WhenAll
            let recorded = spends |> Array.choose (function SpendRecorded id -> Some id | SpendExhausted -> None)
            assertEqual 100 recorded.Length
            do! check free PassPlan 0
            do! check pro ProPlan 99
            do! credits.Refund(recorded[0], ct)
            do! check free PassPlan 1
            let expiredPurchase =
                { purchase with
                    SessionId = purchase.SessionId + "term"
                    UserId = user + "_term"
                    PurchasedAt = purchase.PurchasedAt.AddDays(-30.) }
            let! grantedExpired = passes.Grant(expiredPurchase, ct)
            assertEqual true grantedExpired
            do! check (context expiredPurchase.UserId false None) FreePlan 4
            let period = PassPeriod expiredPurchase.SessionId
            let charge =
                { UserId = Some expiredPurchase.UserId
                  Period = period
                  Email = None
                  Plan = PassPlan
                  Feature = Tailor
                  IpHash = "test"
                  Fingerprint = None
                  UserAgent = None
                  RunId = None }
            let! exhausted = store.TryRecordUsage(charge, [ ByUser(expiredPurchase.UserId, period) ], 100, ct)
            assertEqual SpendExhausted exhausted

            let overlapUser = user + "_overlap"
            let overlapCtx = context overlapUser false None
            let overlapPaidAt = purchase.PurchasedAt.AddMinutes(-10.)
            let firstPass =
                { purchase with
                    SessionId = purchase.SessionId + "first"
                    UserId = overlapUser
                    PurchasedAt = overlapPaidAt }
            let secondPass =
                { purchase with
                    SessionId = purchase.SessionId + "second"
                    UserId = overlapUser
                    PurchasedAt = overlapPaidAt.AddMinutes(5.) }
            let! grantedFirst = passes.Grant(firstPass, ct)
            let! grantedSecond = passes.Grant(secondPass, ct)
            assertEqual (true, true) (grantedFirst, grantedSecond)
            do! checkPass overlapCtx 200 200
            let! firstNinetyNine = [| for _ in 1..99 -> credits.TrySpend(overlapCtx, Tailor, None, ct) |] |> Task.WhenAll
            let firstNinetyNineKept =
                firstNinetyNine |> Array.choose (function SpendRecorded id -> Some id | SpendExhausted -> None)
            assertEqual 99 firstNinetyNineKept.Length
            do! checkPass overlapCtx 101 200
            let! firstLast = credits.TrySpend(overlapCtx, Tailor, None, ct)
            let firstLastId =
                match firstLast with
                | SpendRecorded id -> id
                | SpendExhausted -> failwith "The last run on the first pass must record"
            let firstKept = Array.append firstNinetyNineKept [| firstLastId |]
            do! checkPass overlapCtx 100 200
            let! secondWave = [| for _ in 1..100 -> credits.TrySpend(overlapCtx, Tailor, None, ct) |] |> Task.WhenAll
            let secondKept = secondWave |> Array.choose (function SpendRecorded id -> Some id | SpendExhausted -> None)
            assertEqual 100 secondKept.Length
            do! checkPass overlapCtx 0 200
            do! credits.Refund(firstKept[0], ct)
            do! checkPass overlapCtx 1 200

            let mixedUser = user + "_mixed"
            let mixedCtx = context mixedUser false None
            let mixedActive =
                { purchase with
                    SessionId = purchase.SessionId + "mixed"
                    UserId = mixedUser }
            let mixedExpired =
                { purchase with
                    SessionId = purchase.SessionId + "mixedexp"
                    UserId = mixedUser
                    PurchasedAt = purchase.PurchasedAt.AddDays(-31.) }
            let! grantedMixedExpired = passes.Grant(mixedExpired, ct)
            let! grantedMixedActive = passes.Grant(mixedActive, ct)
            assertEqual (true, true) (grantedMixedExpired, grantedMixedActive)
            do! checkPass mixedCtx 100 100

            let switchUser = user + "_switch"
            let switchCtx = context switchUser false None
            let switchPaidAt = purchase.PurchasedAt.AddMinutes(-10.)
            let switchFirst =
                { purchase with
                    SessionId = purchase.SessionId + "switch1"
                    UserId = switchUser
                    PurchasedAt = switchPaidAt }
            let switchSecond =
                { purchase with
                    SessionId = purchase.SessionId + "switch2"
                    UserId = switchUser
                    PurchasedAt = switchPaidAt.AddMinutes(5.) }
            let! grantedSwitchFirst = passes.Grant(switchFirst, ct)
            let! grantedSwitchSecond = passes.Grant(switchSecond, ct)
            assertEqual (true, true) (grantedSwitchFirst, grantedSwitchSecond)
            let! switched = [| for _ in 1..220 -> credits.TrySpend(switchCtx, Tailor, None, ct) |] |> Task.WhenAll
            let switchedKept = switched |> Array.choose (function SpendRecorded id -> Some id | SpendExhausted -> None)
            assertEqual 200 switchedKept.Length
            do! checkPass switchCtx 0 200

            let raceUser = user + "_race"
            let raceCtx = context raceUser false None
            let racePaidAt = purchase.PurchasedAt.AddMinutes(-10.)
            let raceFirst =
                { purchase with
                    SessionId = purchase.SessionId + "race1"
                    UserId = raceUser
                    PurchasedAt = racePaidAt }
            let raceSecond =
                { purchase with
                    SessionId = purchase.SessionId + "race2"
                    UserId = raceUser
                    PurchasedAt = racePaidAt.AddMinutes(5.) }
            let! grantedRaceFirst = passes.Grant(raceFirst, ct)
            let! grantedRaceSecond = passes.Grant(raceSecond, ct)
            assertEqual (true, true) (grantedRaceFirst, grantedRaceSecond)
            let! raceFirstWave = [| for _ in 1..100 -> credits.TrySpend(raceCtx, Tailor, None, ct) |] |> Task.WhenAll
            let raceFirstKept =
                raceFirstWave |> Array.choose (function SpendRecorded id -> Some id | SpendExhausted -> None)
            assertEqual 100 raceFirstKept.Length
            do! checkPass raceCtx 100 200
            use raceLock = new NpgsqlConnection(connection)
            do! raceLock.OpenAsync(ct)
            let! raceTxValue = raceLock.BeginTransactionAsync(ct)
            use raceTx = raceTxValue
            use lockCmd =
                new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@LockKey, 0))", raceLock, raceTx)
            lockCmd.Parameters.AddWithValue("LockKey", PassSpendLock.key raceUser) |> ignore
            let! _ = lockCmd.ExecuteNonQueryAsync(ct)
            let spendTask =
                Task.Run(fun () -> credits.TrySpend(raceCtx, Tailor, None, ct).GetAwaiter().GetResult())
            let refundTask =
                Task.Run(fun () -> credits.Refund(raceFirstKept[0], ct).GetAwaiter().GetResult())
            do! Task.Delay 400
            assertEqual false spendTask.IsCompleted
            assertEqual false refundTask.IsCompleted
            do! raceTx.CommitAsync(ct)
            let! spendResult = spendTask
            do! refundTask
            match spendResult with
            | SpendRecorded _ -> ()
            | SpendExhausted -> failwith "A refund racing with spend must not reject remaining runs on another pass"
            do! checkPass raceCtx 100 200

            let grantSpendUser = user + "_grantspend"
            let grantSpendCtx = context grantSpendUser false None
            do! check grantSpendCtx FreePlan 4
            use grantSpendLock = new NpgsqlConnection(connection)
            do! grantSpendLock.OpenAsync(ct)
            let! grantSpendTxValue = grantSpendLock.BeginTransactionAsync(ct)
            use grantSpendTx = grantSpendTxValue
            use grantSpendLockCmd =
                new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended(@LockKey, 0))", grantSpendLock, grantSpendTx)
            grantSpendLockCmd.Parameters.AddWithValue("LockKey", PassSpendLock.key grantSpendUser) |> ignore
            let! _ = grantSpendLockCmd.ExecuteNonQueryAsync(ct)
            let grantSpendTask =
                Task.Run(fun () -> credits.TrySpend(grantSpendCtx, Tailor, None, ct).GetAwaiter().GetResult())
            do! Task.Delay 400
            assertEqual false grantSpendTask.IsCompleted
            let grantedDuringSpend =
                { purchase with
                    SessionId = purchase.SessionId + "grantspend"
                    UserId = grantSpendUser
                    PurchasedAt = purchase.PurchasedAt.AddMinutes(-10.) }
            let! grantedWhileSpending = passes.Grant(grantedDuringSpend, ct)
            assertEqual true grantedWhileSpending
            do! grantSpendTx.CommitAsync(ct)
            let! grantSpendResult = grantSpendTask
            match grantSpendResult with
            | SpendRecorded _ -> ()
            | SpendExhausted ->
                failwith "A grant racing with spend must not report exhaustion when the account has usable credits"
            do! checkPass grantSpendCtx 99 100

            use refuseStripe =
                { new HttpMessageHandler() with
                    member _.SendAsync(_, _) =
                        task { return failwith "Stripe must not be called" } }
            match! (stripeClient refuseStripe None (Some fulfillment)).GetOffer(ct) with
            | None -> ()
            | Some _ -> failwith "Sales without a webhook signer must not offer a pass"
            match! (stripeClient refuseStripe None (Some fulfillment)).CreateCheckout(user, ct) with
            | Unavailable -> ()
            | other -> failwithf "Sales without a webhook signer must not open checkout, got %A" other

            let inspectUser = user + "_inspect"
            let inspectPurchase =
                { purchase with SessionId = purchase.SessionId + "inspect"; UserId = inspectUser }
            use inspectStripe =
                { new HttpMessageHandler() with
                    member _.SendAsync(_, _) =
                        task {
                            return
                                new HttpResponseMessage(
                                    HttpStatusCode.OK,
                                    Content = new StringContent(paidSessionJson inspectPurchase, Encoding.UTF8, "application/json")
                                )
                        } }
            match! (stripeClient inspectStripe None (Some fulfillment)).InspectPaid(inspectPurchase.SessionId, ct) with
            | Some paid ->
                assertEqual inspectPurchase paid
                let! grantedInspect = passes.Grant(paid, ct)
                assertEqual true grantedInspect
                do! check (context inspectUser false None) PassPlan 100
            | None -> failwith "Fulfillment must inspect paid sessions when sales/origin are off"

            use checkoutCreateTransport =
                { new HttpMessageHandler() with
                    member _.SendAsync(_, _) =
                        task {
                            let sessionId = "cs_test_" + Guid.NewGuid().ToString("N").Substring(0, 24)
                            let json =
                                $"""{{"id":"{sessionId}","url":"https://checkout.stripe.com/c/pay/{sessionId}"}}"""
                            return
                                new HttpResponseMessage(
                                    HttpStatusCode.OK,
                                    Content = new StringContent(json, Encoding.UTF8, "application/json")
                                )
                        } }
            use refuseProvider = passHandlerServices passes refuseStripe None (Some fulfillment)
            let! offerHidden = invokePass PassHandlers.offer refuseProvider user false
            let! checkoutHidden = invokePass PassHandlers.checkout refuseProvider (user + "_fresh") false
            assertEqual 404 offerHidden
            assertEqual 404 checkoutHidden

            use entitledProvider = passHandlerServices passes refuseStripe (Some selling) (Some fulfillment)
            let! blockedActive = invokePass PassHandlers.checkout entitledProvider overlapUser false
            let! blockedPro = invokePass PassHandlers.checkout entitledProvider user true
            assertEqual 409 blockedActive
            assertEqual 409 blockedPro

            use createProvider = passHandlerServices passes checkoutCreateTransport (Some selling) (Some fulfillment)
            let! expiredCheckout = invokePass PassHandlers.checkout createProvider expiredPurchase.UserId false
            assertEqual 200 expiredCheckout

            printfn "Pass checks passed: unique session grant, Charge.created clock, webhook/recovery, repurchase after expiry, ack isolation, config, auth claims, cap, Pro overlap, summed remaining runs, pass spend/refund lock, grant/spend snapshot, sales require webhook signer."
        }
    run.GetAwaiter().GetResult()
    0

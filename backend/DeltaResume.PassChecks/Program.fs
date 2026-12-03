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

let context userId pro =
    let ctx = DefaultHttpContext()
    ctx.User <-
        ClaimsPrincipal(
            ClaimsIdentity([ Claim("sub", userId); Claim("pla", if pro then "u:pro" else "") ], "test")
        )
    ctx

let webhookSecret = "local-webhook-test"
let sign (body: byte array) (at: DateTimeOffset) =
    let timestamp = string (at.ToUnixTimeSeconds())
    let signed = Array.append (Encoding.ASCII.GetBytes(timestamp + ".")) body
    let hash = HMACSHA256.HashData(Encoding.UTF8.GetBytes webhookSecret, signed) |> Convert.ToHexString
    $"t={timestamp},v1={hash}"

let webhookChecks (purchase: PassPurchase) =
    let deliveryAt = purchase.PurchasedAt.AddMinutes(15.)
    let payload state marker =
        JsonSerializer.SerializeToUtf8Bytes(
            {| ``type`` = "checkout.session.completed"
               created = purchase.PurchasedAt.ToUnixTimeSeconds()
               data =
                {| ``object`` =
                    {| ``object`` = "checkout.session"
                       id = purchase.SessionId
                       status = "complete"
                       mode = "payment"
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
    assertEqual (Paid purchase) (read body signature)
    assertEqual Invalid (read (payload "unpaid" marker) signature)
    assertEqual Invalid (read body (sign body purchase.PurchasedAt))
    for ignored in [ payload "unpaid" marker; payload "paid" "unrelated" ] do
        assertEqual Ignore (read ignored (sign ignored deliveryAt))
    body

let checkWebhookDelivery (store: PostgresPassStore) (purchase: PassPurchase) =
    task {
        let body = webhookChecks purchase
        let ct = CancellationToken.None
        let! _ = store.OpenCheckout(purchase.UserId, (fun _ -> Task.FromResult(CheckoutReady "url", Some purchase.SessionId)), ct)
        let mutable deliveries = 0
        use transport =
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
                        deliveries <- deliveries + 1
                        return new HttpResponseMessage(if deliveries = 1 then HttpStatusCode.ServiceUnavailable else HttpStatusCode.NoContent)
                    } }
        let factory =
            { new IHttpClientFactory with
                member _.CreateClient(_) =
                    new HttpClient(transport, false, BaseAddress = Uri("https://example.test/")) }
        let services = ServiceCollection()
        services.AddGiraffe() |> ignore
        services.AddLogging() |> ignore
        services.AddSingleton<PostgresPassStore>(store) |> ignore
        services.AddSingleton<PassWebhookOptions>({ SigningSecret = Some webhookSecret }) |> ignore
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
        assertEqual 503 first
        let! after = store.FindPurchase(purchase.SessionId, purchase.UserId, ct)
        assertEqual (Some purchase) after
        let! retries = [| for _ in 1..3 -> deliver signature |] |> Task.WhenAll
        assertEqual [| 204; 204; 204 |] retries
        assertEqual 2 deliveries
    }

[<EntryPoint>]
let main _ =
    let connection = Environment.GetEnvironmentVariable "PASS_TEST_DATABASE"
    if String.IsNullOrWhiteSpace connection then
        failwith "Set PASS_TEST_DATABASE to an Npgsql connection string for a disposable database."

    Schema.init connection
    let run =
        task {
            let ct = CancellationToken.None
            let passes = PostgresPassStore(connection)
            let store = PostgresCreditStore(connection) :> CreditStore
            let options =
                { IpHashSalt = "disposable-pass-checks"
                  TrustForwardedHeaders = false
                  UnlimitedGuestCredits = false }
            let credits = CreditService(store, options)
            let user = "test_" + Guid.NewGuid().ToString("N")
            let free = context user false
            let pro = context user true
            let purchase =
                { SessionId = "cs_test_" + Guid.NewGuid().ToString("N")
                  UserId = user
                  PurchasedAt = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                  AmountMinor = 1900L
                  Currency = "USD"
                  AnalyticsClientId = None }

            do! checkWebhookDelivery passes { purchase with SessionId = purchase.SessionId + "webhook"; UserId = user + "_webhook" }

            let mutable creations = 0
            let start (previous: string option) =
                task {
                    if previous.IsNone then
                        creations <- creations + 1
                        return CheckoutReady "checkout-url", Some purchase.SessionId
                    else
                        assertEqual (Some purchase.SessionId) previous
                        return CheckoutReady "checkout-url", None
                }

            let! checkouts =
                [| for _ in 1..4 -> passes.OpenCheckout(user, start, ct) |]
                |> Task.WhenAll
            assertEqual 1 creations
            assertEqual (Array.create 4 (CheckoutReady "checkout-url")) checkouts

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
            let! blocked = passes.OpenCheckout(user, start, ct)
            assertEqual CheckoutBlocked blocked
            let! ownerReceipt = passes.FindPurchase(purchase.SessionId, user, ct)
            assertEqual (Some purchase) ownerReceipt
            let! otherReceipt = passes.FindPurchase(purchase.SessionId, "another-user", ct)
            assertEqual None otherReceipt
            let! before = passes.FindActive(user, purchase.PurchasedAt.AddSeconds(-1.), ct)
            let! start = passes.FindActive(user, purchase.PurchasedAt, ct)
            let! last = passes.FindActive(user, (PassPurchase.expiresAt purchase).AddSeconds(-1.), ct)
            let! endOfPass = passes.FindActive(user, PassPurchase.expiresAt purchase, ct)
            assertEqual (None, Some purchase.SessionId, Some purchase.SessionId, None) (before, start, last, endOfPass)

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
                let expired = { purchase with SessionId = purchase.SessionId + "old"; UserId = user + "_old"; PurchasedAt = purchase.PurchasedAt.AddDays(-30.) }
                task {
                    let! _ = passes.OpenCheckout(expired.UserId, (fun _ -> Task.FromResult(CheckoutReady "url", Some expired.SessionId)), ct)
                    let! granted = passes.Grant(expired, ct)
                    assertEqual true granted
                    do! check (context expired.UserId false) FreePlan 4
                    let period = PassPeriod expired.SessionId
                    let charge =
                        { UserId = Some expired.UserId; Period = period; Email = None; Plan = PassPlan; Feature = Tailor
                          IpHash = "test"; Fingerprint = None; UserAgent = None; RunId = None }
                    return! store.TryRecordUsage(charge, [ ByUser(expired.UserId, period) ], 100, ct)
                }
            assertEqual SpendExhausted exhausted

            printfn "Pass checks passed: checkout reuse, webhook signatures and payment filtering, account binding, idempotency, exact expiry, cap under concurrency, refunds, Pro precedence, analytics retry."
        }
    run.GetAwaiter().GetResult()
    0

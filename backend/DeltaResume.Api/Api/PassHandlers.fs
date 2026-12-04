namespace DeltaResume.Api

open System
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Giraffe
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open DeltaResume.Application
open DeltaResume.Domain
open DeltaResume.Infrastructure

type PassWebhookOptions = { SigningSecret: string option }

module PassHandlers =
    let private error status code message : HttpHandler =
        setStatusCode status >=> json {| Code = code; Message = message |}

    let private notFound =
        error StatusCodes.Status404NotFound "not_found" "No pass available."

    let private unauthorized =
        error StatusCodes.Status401Unauthorized "auth_required" "Sign in to manage your pass."

    let private conflict =
        error StatusCodes.Status409Conflict "already_entitled" "You already have an active pass or Pro."

    let private pending =
        error StatusCodes.Status409Conflict "payment_pending" "Your previous checkout is awaiting confirmation. Check your credits shortly."

    let private unavailable =
        error StatusCodes.Status503ServiceUnavailable "pass_unavailable" "The pass service is temporarily unavailable."

    let private invalidRequest =
        error StatusCodes.Status400BadRequest "invalid_input" "Invalid pass checkout request."

    let private logError (ctx: HttpContext) message (ex: exn) =
        // Do not log request/response data or provider exception messages, which may contain secrets.
        ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("DeltaResume.Pass")
            .LogError("{Message} ({ExceptionType})", message, ex.GetType().Name)

    let offer: HttpHandler =
        fun next ctx ->
            task {
                ctx.Response.Headers.CacheControl <- "no-store"
                let stripe = ctx.RequestServices.GetRequiredService<StripePassClient>()

                try
                    match! stripe.GetOffer(ctx.RequestAborted) with
                    | None -> return! notFound next ctx
                    | Some(amount, currency) ->
                        return! json {| Value = decimal amount / 100M; Currency = currency |} next ctx
                with ex when not ctx.RequestAborted.IsCancellationRequested ->
                    logError ctx "Failed to get the Stripe pass offer" ex
                    return! unavailable next ctx
            }

    let private quoteConflict =
        error StatusCodes.Status409Conflict "price_changed" "The pass price changed. Refresh and try again."

    let private parseCheckoutBody (ctx: HttpContext) =
        task {
            let bodyDetection = ctx.Features.Get<IHttpRequestBodyDetectionFeature>()

            if ctx.Request.ContentLength = Nullable 0L
               || (not (isNull bodyDetection) && not bodyDetection.CanHaveBody) then
                return Ok({ ClientId = None; SessionId = None }, None)
            else
                try
                    use! body = JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken = ctx.RequestAborted)

                    if body.RootElement.ValueKind <> JsonValueKind.Object then
                        return Error()
                    else
                        let readString (name: string) parse =
                            match body.RootElement.TryGetProperty name with
                            | true, id when id.ValueKind = JsonValueKind.String -> parse (id.GetString())
                            | _ -> None

                        let value =
                            match body.RootElement.TryGetProperty "value" with
                            | true, field when field.ValueKind = JsonValueKind.Number ->
                                match field.TryGetDecimal() with
                                | true, amount when amount > 0M -> Some amount
                                | _ -> None
                            | _ -> None

                        let currency =
                            match body.RootElement.TryGetProperty "currency" with
                            | true, field when field.ValueKind = JsonValueKind.String ->
                                let text = field.GetString()
                                if String.IsNullOrWhiteSpace text then None else Some text
                            | _ -> None

                        if value.IsSome <> currency.IsSome then
                            return Error()
                        else
                            let quoted =
                                match value, currency with
                                | Some amount, Some code -> Some(amount, code)
                                | _ -> None

                            return
                                Ok(
                                    { ClientId = readString "clientId" StripePass.analyticsClientId
                                      SessionId = readString "sessionId" StripePass.analyticsSessionId },
                                    quoted
                                )
                with :? JsonException ->
                    return Error()
        }

    let private quotedOfferMatches amount currency (value: decimal) clientCurrency =
        String.Equals(clientCurrency, currency, StringComparison.OrdinalIgnoreCase)
        && Decimal.Round(value * 100M, 0, MidpointRounding.AwayFromZero) = decimal amount

    let private tryDeliverAnalytics (store: PostgresPassStore) (analytics: PassAnalyticsClient) sessionId ct =
        task {
            if analytics.Enabled then
                try
                    do! store.DeliverPurchase(sessionId, (fun saved -> analytics.SendPurchase(saved, ct)), ct)
                with _ ->
                    ()
        }

    let private fulfill
        (ctx: HttpContext)
        (store: PostgresPassStore)
        (analytics: PassAnalyticsClient)
        (purchase: PassPurchase)
        ct
        =
        task {
            let! registered = store.Grant(purchase, ct)

            if not registered then
                do! store.RecordMismatch(purchase.SessionId, Some purchase.UserId, "unregistered_or_mismatched_account", ct)
                logError ctx "Pass webhook did not match a registered checkout" (Exception "unregistered_pass_session")
                return false
            else
                do! tryDeliverAnalytics store analytics purchase.SessionId ct
                return true
        }

    let checkout: HttpHandler =
        fun next ctx ->
            task {
                ctx.Response.Headers.CacheControl <- "no-store"
                let identity = Identity.resolve (ctx.RequestServices.GetRequiredService<IdentityOptions>()) ctx

                match identity with
                | GuestVisitor _ -> return! unauthorized next ctx
                | AuthenticatedUser(userId, plan) ->
                    let store = ctx.RequestServices.GetRequiredService<PostgresPassStore>()
                    let stripe = ctx.RequestServices.GetRequiredService<StripePassClient>()
                    let analytics = ctx.RequestServices.GetRequiredService<PassAnalyticsClient>()
                    try
                        match! parseCheckoutBody ctx with
                        | Error _ -> return! invalidRequest next ctx
                        | Ok(attribution, clientQuote) ->
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30.))
                            let ct = timeout.Token
                            let ops =
                                { Inspect = fun sessionId -> stripe.InspectCheckout(sessionId, ct)
                                  Create =
                                    fun (attemptId, storedQuote, storedAnalytics, storedOrigin) ->
                                        stripe.CreateCheckout(
                                            userId,
                                            storedQuote,
                                            storedAnalytics,
                                            storedOrigin,
                                            attemptId,
                                            ct
                                        )
                                  Expire = fun sessionId -> stripe.ExpireCheckout(sessionId, ct) }

                            let! offer =
                                task {
                                    try
                                        return! stripe.GetOffer(ct)
                                    with ex when not ct.IsCancellationRequested ->
                                        logError ctx "Failed to get the Stripe pass offer during checkout" ex
                                        return None
                                }

                            let respond result =
                                match result with
                                | CheckoutReady url -> json {| Url = url |} next ctx
                                | CheckoutBlocked -> conflict next ctx
                                | CheckoutPending -> pending next ctx
                                | CheckoutUnavailable -> notFound next ctx

                            match offer with
                            | None ->
                                let! result =
                                    store.OpenCheckout(userId, (plan = ProPlan), None, attribution, stripe.AppOrigin, ops, ct)
                                match result with
                                | CheckoutReady _ -> return! notFound next ctx
                                | other -> return! respond other
                            | Some(amount, currency) ->
                                match clientQuote with
                                | None -> return! invalidRequest next ctx
                                | Some(value, clientCurrency) when not (quotedOfferMatches amount currency value clientCurrency) ->
                                    return! quoteConflict next ctx
                                | Some _ ->
                                    let quote = { PriceId = stripe.PriceId; AmountMinor = amount }
                                    let! result =
                                        store.OpenCheckout(
                                            userId,
                                            (plan = ProPlan),
                                            Some quote,
                                            attribution,
                                            stripe.AppOrigin,
                                            ops,
                                            ct
                                        )
                                    return! respond result
                    with ex when not ctx.RequestAborted.IsCancellationRequested && not (ex :? BadHttpRequestException) ->
                        logError ctx "Failed to create a Stripe pass checkout" ex
                        return! unavailable next ctx
            }

    let status: HttpHandler =
        fun next ctx ->
            task {
                ctx.Response.Headers.CacheControl <- "no-store"

                match Identity.tryGetAuthenticatedUserId ctx.User with
                | None -> return! unauthorized next ctx
                | Some userId ->
                    let sessionId = ctx.Request.Query["sessionId"]

                    if sessionId.Count <> 1 || not (StripePass.isSessionId sessionId[0]) then
                        return! notFound next ctx
                    else
                        let store = ctx.RequestServices.GetRequiredService<PostgresPassStore>()

                        try
                            let stripe = ctx.RequestServices.GetRequiredService<StripePassClient>()
                            let analytics = ctx.RequestServices.GetRequiredService<PassAnalyticsClient>()
                            let ct = ctx.RequestAborted
                            let respond purchase =
                                json {| ExpiresAt = PassPurchase.expiresAt purchase |} next ctx

                            match! store.FindPurchase(sessionId[0], userId, ct) with
                            | Some purchase ->
                                do! tryDeliverAnalytics store analytics purchase.SessionId ct
                                return! respond purchase
                            | None ->
                                let! registered = store.IsRegisteredSession(userId, sessionId[0], ct)

                                if not registered then
                                    return! notFound next ctx
                                else
                                    match! stripe.InspectCheckout(sessionId[0], ct) with
                                    | ViewPaid purchase when purchase.UserId = userId ->
                                        let! granted = fulfill ctx store analytics purchase ct
                                        if granted then return! respond purchase else return! notFound next ctx
                                    | _ -> return! notFound next ctx
                        with ex when not ctx.RequestAborted.IsCancellationRequested ->
                            logError ctx "Failed to look up a pass purchase" ex
                            return! unavailable next ctx
            }

    let webhook: HttpHandler =
        fun next ctx ->
            task {
                let options = ctx.RequestServices.GetRequiredService<PassWebhookOptions>()

                match options.SigningSecret with
                | None -> return! notFound next ctx
                | Some secret ->
                    let signature = ctx.Request.Headers["Stripe-Signature"].ToString()
                    let ct = ctx.RequestAborted
                    let invalid = error StatusCodes.Status400BadRequest "invalid_webhook" "Invalid Stripe webhook."

                    if String.IsNullOrWhiteSpace signature then
                        return! invalid next ctx
                    else
                        use body = new MemoryStream()
                        do! ctx.Request.Body.CopyToAsync(body, ct)

                        match StripePass.readWebhook DateTimeOffset.UtcNow secret signature (body.ToArray()) with
                        | Invalid -> return! invalid next ctx
                        | Ignore -> return! setStatusCode StatusCodes.Status204NoContent next ctx
                        | Paid(sessionId, userId) ->
                            let store = ctx.RequestServices.GetRequiredService<PostgresPassStore>()
                            let analytics = ctx.RequestServices.GetRequiredService<PassAnalyticsClient>()
                            let stripe = ctx.RequestServices.GetRequiredService<StripePassClient>()

                            try
                                match! stripe.InspectCheckout(sessionId, ct) with
                                | ViewPaid purchase when purchase.UserId = userId ->
                                    let! _ = fulfill ctx store analytics purchase ct
                                    return! setStatusCode StatusCodes.Status204NoContent next ctx
                                | ViewPaid purchase ->
                                    do! store.RecordMismatch(sessionId, Some purchase.UserId, "webhook_user_mismatch", ct)
                                    return! setStatusCode StatusCodes.Status204NoContent next ctx
                                | ViewUnknown
                                | ViewPendingPayment -> return! unavailable next ctx
                                | ViewOpen _
                                | ViewExpired -> return! setStatusCode StatusCodes.Status204NoContent next ctx
                            with ex when not ct.IsCancellationRequested ->
                                logError ctx "Failed to process a Stripe pass webhook" ex
                                return! unavailable next ctx
            }

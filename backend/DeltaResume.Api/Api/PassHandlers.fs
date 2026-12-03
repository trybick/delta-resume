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

    let private parseClientId (ctx: HttpContext) =
        task {
            let bodyDetection = ctx.Features.Get<IHttpRequestBodyDetectionFeature>()

            if ctx.Request.ContentLength = Nullable 0L
               || (not (isNull bodyDetection) && not bodyDetection.CanHaveBody) then
                return Ok None
            else
                try
                    use! body = JsonDocument.ParseAsync(ctx.Request.Body, cancellationToken = ctx.RequestAborted)

                    if body.RootElement.ValueKind <> JsonValueKind.Object then
                        return Error()
                    else
                        match body.RootElement.TryGetProperty "clientId" with
                        | true, id when id.ValueKind = JsonValueKind.String ->
                            return Ok(StripePass.analyticsClientId (id.GetString()))
                        | _ -> return Ok None
                with :? JsonException ->
                    return Error()
        }

    let private checkoutAttempt (ctx: HttpContext) =
        let key = ctx.Request.Headers["Idempotency-Key"]

        match key.Count, Guid.TryParseExact(key.ToString(), "D") with
        | 0, _ -> Some(Guid.NewGuid())
        | 1, (true, attemptId) -> Some attemptId
        | _ -> None

    let checkout: HttpHandler =
        fun next ctx ->
            task {
                ctx.Response.Headers.CacheControl <- "no-store"
                let identity = Identity.resolve (ctx.RequestServices.GetRequiredService<IdentityOptions>()) ctx

                match identity with
                | GuestVisitor _ -> return! unauthorized next ctx
                | AuthenticatedUser(_, ProPlan) -> return! conflict next ctx
                | AuthenticatedUser(userId, _) ->
                    let store = ctx.RequestServices.GetRequiredService<PostgresPassStore>()
                    let stripe = ctx.RequestServices.GetRequiredService<StripePassClient>()
                    try
                        let! clientId = parseClientId ctx

                        match checkoutAttempt ctx, clientId with
                        | Some attemptId, Ok clientId ->
                            // Register a created Stripe session even if the browser disconnects.
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30.))
                            let ct = timeout.Token
                            let start previous =
                                task {
                                    let! existing =
                                        match previous with
                                        | Some sessionId -> stripe.ResumeCheckout(sessionId, ct)
                                        | None -> Task.FromResult(None)

                                    match existing with
                                    | Some result -> return result, None
                                    | None ->
                                        match! stripe.GetOffer(ct) with
                                        | None -> return CheckoutUnavailable, None
                                        | Some _ ->
                                            match! stripe.CreateCheckout(userId, clientId, attemptId, ct) with
                                            | Some(sessionId, url) -> return CheckoutReady url, Some sessionId
                                            | None -> return CheckoutUnavailable, None
                                }
                            match! store.OpenCheckout(userId, start, ct) with
                            | CheckoutReady url -> return! json {| Url = url |} next ctx
                            | CheckoutBlocked -> return! conflict next ctx
                            | CheckoutPending -> return! pending next ctx
                            | CheckoutUnavailable -> return! notFound next ctx
                        | _ -> return! invalidRequest next ctx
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
                            match! store.FindPurchase(sessionId[0], userId, ctx.RequestAborted) with
                            | None -> return! notFound next ctx
                            | Some purchase ->
                                return! json {| ExpiresAt = PassPurchase.expiresAt purchase |} next ctx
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
                        | Paid purchase ->
                            let store = ctx.RequestServices.GetRequiredService<PostgresPassStore>()
                            let analytics = ctx.RequestServices.GetRequiredService<PassAnalyticsClient>()

                            try
                                // Access is durable before analytics; delivery failures prompt a Stripe
                                // retry of this same purchase, without extending the entitlement.
                                let! registered = store.Grant(purchase, ct)

                                if registered && analytics.Enabled then
                                    do! store.DeliverPurchase(purchase.SessionId, (fun saved -> analytics.SendPurchase(saved, ct)), ct)

                                return! setStatusCode StatusCodes.Status204NoContent next ctx
                            with ex when not ct.IsCancellationRequested ->
                                logError ctx "Failed to process a Stripe pass webhook" ex
                                return! unavailable next ctx
            }

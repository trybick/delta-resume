namespace DeltaResume.Api

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Giraffe
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Logging
open DeltaResume.Application
open DeltaResume.Infrastructure

type PassWebhookOptions = { SigningSecret: string option }

module PassHandlers =
    let private error status code message : HttpHandler =
        setStatusCode status >=> json {| Code = code; Message = message |}

    let private notFound =
        error StatusCodes.Status404NotFound "not_found" "No pass available."

    let private unauthorized =
        error StatusCodes.Status401Unauthorized "auth_required" "Sign in to manage your pass."

    let private unavailable =
        error StatusCodes.Status503ServiceUnavailable "pass_unavailable" "The pass service is temporarily unavailable."

    let private alreadyEntitled =
        error StatusCodes.Status409Conflict "already_entitled" "You already have an active plan."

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

    let private enqueueAnalytics (store: PostgresPassStore) (analytics: PassAnalyticsClient) sessionId =
        if analytics.Enabled then
            ignore (
                Task.Run(fun () ->
                    try
                        store.DeliverPurchase(sessionId, (fun saved -> analytics.SendPurchase(saved, CancellationToken.None)), CancellationToken.None)
                            .GetAwaiter()
                            .GetResult()
                    with _ ->
                        ())
            )

    let private fulfill (store: PostgresPassStore) (analytics: PassAnalyticsClient) (purchase: PassPurchase) ct =
        task {
            let! granted = store.Grant(purchase, ct)

            if granted then
                enqueueAnalytics store analytics purchase.SessionId

            return granted
        }

    let checkout: HttpHandler =
        fun next ctx ->
            task {
                ctx.Response.Headers.CacheControl <- "no-store"
                let identity = Identity.resolve (ctx.RequestServices.GetRequiredService<IdentityOptions>()) ctx

                match identity with
                | GuestVisitor _ -> return! unauthorized next ctx
                | AuthenticatedUser(_, ProPlan) -> return! alreadyEntitled next ctx
                | AuthenticatedUser(userId, _) ->
                    let store = ctx.RequestServices.GetRequiredService<PostgresPassStore>()
                    let stripe = ctx.RequestServices.GetRequiredService<StripePassClient>()
                    let ct = ctx.RequestAborted

                    try
                        match! store.FindActive(userId, DateTimeOffset.UtcNow, ct) with
                        | Some _ -> return! alreadyEntitled next ctx
                        | None ->
                            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30.))
                            match! stripe.CreateCheckout(userId, timeout.Token) with
                            | Created(sessionId, url) -> return! json {| Url = url; SessionId = sessionId |} next ctx
                            | RetryLater -> return! unavailable next ctx
                            | Unavailable -> return! notFound next ctx
                    with ex when not ct.IsCancellationRequested && not (ex :? BadHttpRequestException) ->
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
                        let stripe = ctx.RequestServices.GetRequiredService<StripePassClient>()
                        let analytics = ctx.RequestServices.GetRequiredService<PassAnalyticsClient>()
                        let ct = ctx.RequestAborted
                        let respond purchase =
                            json {| ExpiresAt = PassPurchase.expiresAt purchase |} next ctx

                        try
                            match! store.FindPurchase(sessionId[0], userId, ct) with
                            | Some purchase -> return! respond purchase
                            | None ->
                                match! stripe.InspectPaid(sessionId[0], ct) with
                                | Some purchase when purchase.UserId = userId ->
                                    let! granted = fulfill store analytics purchase ct
                                    if granted then return! respond purchase else return! notFound next ctx
                                | Some purchase ->
                                    do! store.RecordMismatch(sessionId[0], Some purchase.UserId, "recovery_user_mismatch", ct)
                                    return! notFound next ctx
                                | None -> return! notFound next ctx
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
                                match! stripe.InspectPaid(sessionId, ct) with
                                | Some purchase when purchase.UserId = userId ->
                                    let! _ = fulfill store analytics purchase ct
                                    return! setStatusCode StatusCodes.Status204NoContent next ctx
                                | Some purchase ->
                                    do! store.RecordMismatch(sessionId, Some purchase.UserId, "webhook_user_mismatch", ct)
                                    return! setStatusCode StatusCodes.Status204NoContent next ctx
                                | None -> return! unavailable next ctx
                            with ex when not ct.IsCancellationRequested ->
                                logError ctx "Failed to process a Stripe pass webhook" ex
                                return! unavailable next ctx
            }

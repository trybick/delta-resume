namespace DeltaResume.Infrastructure

open System
open System.Threading
open System.Threading.Tasks
open Stripe
open Stripe.Checkout

type StripePackSettings =
    { SecretKey: string
      PriceId: string
      WebhookSecret: string
      AppOrigin: string }

module StripePackSettings =
    let private read (name: string) =
        Environment.GetEnvironmentVariable name
        |> Option.ofObj
        |> Option.filter (String.IsNullOrWhiteSpace >> not)

    let names = [ "STRIPE_SECRET_KEY"; "STRIPE_PACK_PRICE_ID"; "STRIPE_WEBHOOK_SECRET"; "APP_ORIGIN" ]

    let missing () =
        names |> List.filter (fun name -> read name |> Option.isNone)

    let tryLoad () : StripePackSettings option =
        match
            read "STRIPE_SECRET_KEY",
            read "STRIPE_PACK_PRICE_ID",
            read "STRIPE_WEBHOOK_SECRET",
            read "APP_ORIGIN"
        with
        | Some secret, Some priceId, Some webhook, Some origin ->
            Some
                { SecretKey = secret
                  PriceId = priceId
                  WebhookSecret = webhook
                  AppOrigin = origin.TrimEnd '/' }
        | _ -> None

    let isPartial () =
        let absent = missing ()
        absent.Length > 0 && absent.Length < names.Length

type StripePackOptions(settings: StripePackSettings option) =
    member _.Settings = settings

type PackPurchase =
    { SessionId: string
      UserId: string
      Runs: int
      AmountCents: int
      PriceId: string }

module StripePack =
    let private requestOptions (settings: StripePackSettings) =
        RequestOptions(ApiKey = settings.SecretKey)

    let createCheckout (settings: StripePackSettings) (userId: string) (ct: CancellationToken) =
        task {
            let options =
                SessionCreateOptions(
                    Mode = "payment",
                    ClientReferenceId = userId,
                    SuccessUrl = settings.AppOrigin + "/app?pack=success",
                    CancelUrl = settings.AppOrigin + "/app?pack=cancelled",
                    LineItems =
                        ResizeArray(
                            [ SessionLineItemOptions(Price = settings.PriceId, Quantity = Nullable 1L) ]
                        )
                )

            let service = SessionService()
            let! session = service.CreateAsync(options, requestOptions settings, ct)
            return session.Url
        }

    let tryParseEvent (settings: StripePackSettings) (signature: string) (payload: string) : Event option =
        try
            EventUtility.ConstructEvent(payload, signature, settings.WebhookSecret, 300L, false)
            |> Some
        with :? StripeException ->
            None

    let paidSessionId (stripeEvent: Event) : string option =
        if stripeEvent.Type <> EventTypes.CheckoutSessionCompleted then
            None
        else
            match stripeEvent.Data.Object with
            | :? Session as session when session.PaymentStatus = "paid" -> Some session.Id
            | _ -> None

    let private parseRuns (price: Price) : int option =
        if isNull price || isNull price.Metadata then
            None
        else
            match price.Metadata.TryGetValue "runs" with
            | true, value ->
                match Int32.TryParse value with
                | true, runs when runs > 0 -> Some runs
                | _ -> None
            | _ -> None

    let loadPaidPurchase
        (settings: StripePackSettings)
        (sessionId: string)
        (ct: CancellationToken)
        : Task<Result<PackPurchase, string>> =
        task {
            let sessionService = SessionService()
            let request = requestOptions settings
            let! session = sessionService.GetAsync(sessionId, null, request, ct)

            if session.PaymentStatus <> "paid" then
                return Error "unpaid"
            else
                let lineItemOptions = SessionLineItemListOptions()
                lineItemOptions.AddExpand("data.price")
                let lineItemService = SessionLineItemService()
                let! lineItems = lineItemService.ListAsync(sessionId, lineItemOptions, request, ct)

                let item =
                    if isNull lineItems || isNull lineItems.Data then
                        None
                    else
                        lineItems.Data |> Seq.tryHead

                match item with
                | None -> return Error "no_line_item"
                | Some line ->
                    let price = line.Price
                    let userId = session.ClientReferenceId
                    let runs = parseRuns price

                    match
                        String.IsNullOrWhiteSpace userId,
                        runs,
                        isNull price || String.IsNullOrWhiteSpace price.Id
                    with
                    | true, _, _ -> return Error "missing_user"
                    | _, None, _ -> return Error "missing_runs"
                    | _, _, true -> return Error "missing_price"
                    | _, Some runCount, _ ->
                        let amount =
                            if session.AmountTotal.HasValue then
                                int session.AmountTotal.Value
                            else
                                0

                        return
                            Ok
                                { SessionId = session.Id
                                  UserId = userId
                                  Runs = runCount
                                  AmountCents = amount
                                  PriceId = price.Id }
        }

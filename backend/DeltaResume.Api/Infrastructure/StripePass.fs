namespace DeltaResume.Infrastructure

open System
open System.Buffers.Binary
open System.Globalization
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Net.Http.Json
open System.Security.Cryptography
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open DeltaResume.Application

type StripePassOptions =
    { SecretKey: string
      PriceId: string
      AppOrigin: Uri }

type PassAnalyticsOptions =
    { MeasurementId: string
      ApiSecret: string }

type PassEnvironment =
    { Selling: StripePassOptions option
      StripeSecret: string option
      WebhookSecret: string option
      Analytics: PassAnalyticsOptions option
      Warnings: string list }

module PassConfiguration =
    let fromValues (read: string -> string option) : PassEnvironment =
        let tryOrigin value =
            match Uri.TryCreate(value, UriKind.Absolute) with
            | true, origin when
                (origin.Scheme = Uri.UriSchemeHttps || (origin.Scheme = Uri.UriSchemeHttp && origin.IsLoopback))
                && origin.AbsolutePath = "/"
                && origin.Query = ""
                && origin.Fragment = ""
                && origin.UserInfo = "" -> Some origin
            | _ -> None

        let key = read "STRIPE_SECRET_KEY"
        let priceId = read "STRIPE_PASS_PRICE_ID"
        let origin = read "PASS_APP_ORIGIN"
        let webhook = read "STRIPE_PASS_WEBHOOK_SECRET"
        let measurement = read "GA4_MEASUREMENT_ID"
        let apiSecret = read "GA4_API_SECRET"

        let selling, sellingWarnings =
            match key, priceId, origin with
            | None, None, None -> None, []
            | Some secret, Some price, Some rawOrigin ->
                match tryOrigin rawOrigin with
                | Some appOrigin ->
                    Some { SecretKey = secret; PriceId = price; AppOrigin = appOrigin }, []
                | None -> None, [ "PASS_APP_ORIGIN must be an HTTPS origin (or a loopback HTTP origin); pass sales are off." ]
            | _ ->
                None,
                [ "Pass sales require STRIPE_SECRET_KEY, STRIPE_PASS_PRICE_ID, and PASS_APP_ORIGIN together; existing routes stay up." ]

        let analytics, analyticsWarnings =
            match measurement, apiSecret with
            | None, None -> None, []
            | Some id, Some secret -> Some { MeasurementId = id; ApiSecret = secret }, []
            | _ ->
                None,
                [ "Pass analytics requires both GA4_MEASUREMENT_ID and GA4_API_SECRET; purchases still charge." ]

        { Selling = selling
          StripeSecret = key
          WebhookSecret = webhook
          Analytics = analytics
          Warnings = sellingWarnings @ analyticsWarnings }

module private ProviderJson =
    let property name (value: JsonElement) =
        match value.ValueKind with
        | JsonValueKind.Object ->
            match value.TryGetProperty(name: string) with
            | true, field -> Some field
            | _ -> None
        | _ -> None

    let string name value =
        property name value
        |> Option.filter (fun field -> field.ValueKind = JsonValueKind.String)
        |> Option.map _.GetString()

    let integer name value =
        property name value
        |> Option.bind (fun field ->
            if field.ValueKind = JsonValueKind.Number then
                match field.TryGetInt64() with
                | true, number -> Some number
                | _ -> None
            else
                None)

    let isTrue name value =
        property name value |> Option.exists (fun field -> field.ValueKind = JsonValueKind.True)

type StripePassEvent =
    | Ignore
    | Invalid
    | Paid of sessionId: string * userId: string

module StripePass =
    [<Literal>]
    let private Marker = "delta-resume-30-day-pass-v1"

    [<Literal>]
    let private MarkerKey = "delta_resume_product"

    [<Literal>]
    let private UserKey = "delta_resume_user_id"

    [<Literal>]
    let private AnalyticsClientKey = "analytics_client_id"

    [<Literal>]
    let private AnalyticsSessionKey = "analytics_session_id"

    let private signatureTolerance = TimeSpan.FromMinutes 5.0
    let private sessionPattern = Regex(@"\Acs_(?:test|live)_[A-Za-z0-9]{1,240}\z", RegexOptions.CultureInvariant)
    let private clientIdPattern = Regex(@"\A[0-9]{1,20}\.[0-9]{1,20}\z", RegexOptions.CultureInvariant)
    let private gaSessionPattern = Regex(@"\A[0-9]{1,20}\z", RegexOptions.CultureInvariant)

    let isSessionId (value: string) =
        not (isNull value) && value.Length <= 248 && sessionPattern.IsMatch value

    let analyticsClientId (value: string) =
        if not (isNull value) && value.Length <= 41 && clientIdPattern.IsMatch value then
            Some value
        else
            None

    let analyticsSessionId (value: string) =
        if not (isNull value) && value.Length <= 20 && gaSessionPattern.IsMatch value then
            Some value
        else
            None

    let private isFreshSignature (now: DateTimeOffset) (secret: string) (header: string) (body: byte array) =
        let fields = header.Split(',', StringSplitOptions.TrimEntries)
        let timestamps = fields |> Array.filter (fun part -> part.StartsWith("t=", StringComparison.Ordinal))

        match timestamps with
        | [| field |] ->
            let timestamp = field.Substring 2

            match Int64.TryParse(timestamp, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, seconds when
                seconds >= now.ToUnixTimeSeconds() - int64 signatureTolerance.TotalSeconds
                && seconds <= now.ToUnixTimeSeconds() + int64 signatureTolerance.TotalSeconds ->
                use hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes secret)
                hmac.AppendData(Encoding.ASCII.GetBytes(timestamp + "."))
                hmac.AppendData(body)
                let expected = hmac.GetHashAndReset()

                fields
                |> Array.exists (fun part ->
                    if part.Length = 67 && part.StartsWith("v1=", StringComparison.Ordinal) then
                        try
                            let actual = Convert.FromHexString(part.Substring 3)
                            CryptographicOperations.FixedTimeEquals(
                                ReadOnlySpan<byte>(expected),
                                ReadOnlySpan<byte>(actual)
                            )
                        with :? FormatException ->
                            false
                    else
                        false)
            | _ -> false
        | _ -> false

    let private onlyCard (session: JsonElement) =
        ProviderJson.property "payment_method_types" session
        |> Option.exists (fun field ->
            field.ValueKind = JsonValueKind.Array
            && field.GetArrayLength() = 1
            && field[0].ValueKind = JsonValueKind.String
            && field[0].GetString() = "card")

    [<Literal>]
    let AttemptKey = "delta_resume_attempt_id"

    let chargeCreated (session: JsonElement) =
        match ProviderJson.property "payment_intent" session with
        | Some pi when pi.ValueKind = JsonValueKind.Object ->
            match ProviderJson.property "latest_charge" pi with
            | Some charge when charge.ValueKind = JsonValueKind.Object -> ProviderJson.integer "created" charge
            | _ -> None
        | _ -> None

    let paidPurchase (now: DateTimeOffset) (session: JsonElement) =
        let metadata = ProviderJson.property "metadata" session

        if Option.bind (ProviderJson.string MarkerKey) metadata <> Some Marker then
            None
        elif ProviderJson.string "object" session <> Some "checkout.session"
             || ProviderJson.string "mode" session <> Some "payment"
             || ProviderJson.string "status" session <> Some "complete"
             || not (onlyCard session) then
            None
        elif ProviderJson.string "payment_status" session <> Some "paid" then
            None
        else
            match
                ProviderJson.string "id" session,
                Option.bind (ProviderJson.string UserKey) metadata,
                ProviderJson.integer "amount_total" session,
                ProviderJson.string "currency" session,
                chargeCreated session
            with
            | Some sessionId, Some userId, Some amount, Some "usd", Some paidAt when
                isSessionId sessionId
                && not (String.IsNullOrWhiteSpace userId)
                && userId.Length <= 500
                && amount > 0L
                && paidAt > 0L
                && paidAt <= (now + signatureTolerance).ToUnixTimeSeconds() ->
                Some
                    { SessionId = sessionId
                      UserId = userId
                      PurchasedAt = DateTimeOffset.FromUnixTimeSeconds paidAt
                      AmountMinor = amount
                      Currency = "USD"
                      AnalyticsClientId =
                        metadata
                        |> Option.bind (ProviderJson.string AnalyticsClientKey)
                        |> Option.bind analyticsClientId
                      AnalyticsSessionId =
                        metadata
                        |> Option.bind (ProviderJson.string AnalyticsSessionKey)
                        |> Option.bind analyticsSessionId }
            | _ -> None

    let checkoutView (now: DateTimeOffset) (session: JsonElement) =
        match ProviderJson.string "status" session with
        | Some "open" ->
            ProviderJson.string "url" session
            |> Option.bind (fun url ->
                match Uri.TryCreate(url, UriKind.Absolute) with
                | true, uri when
                    uri.Scheme = Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo = ""
                    && uri.Host = "checkout.stripe.com" -> Some(ViewOpen url)
                | _ -> None)
            |> Option.defaultValue ViewUnknown
        | Some "complete" when ProviderJson.string "payment_status" session = Some "unpaid" -> ViewPendingPayment
        | Some "complete" ->
            match paidPurchase now session with
            | Some purchase -> ViewPaid purchase
            | None -> ViewUnknown
        | Some "expired" -> ViewExpired
        | _ -> ViewUnknown

    let readWebhook (now: DateTimeOffset) (secret: string) (signature: string) (body: byte array) =
        if not (isFreshSignature now secret signature body) then
            Invalid
        else
            try
                use document = JsonDocument.Parse(ReadOnlyMemory<byte>(body))
                let event = document.RootElement

                match ProviderJson.string "type" event with
                | None -> Invalid
                | Some kind when kind <> "checkout.session.completed" -> Ignore
                | Some _ ->
                    match ProviderJson.property "data" event |> Option.bind (ProviderJson.property "object") with
                    | None -> Invalid
                    | Some session ->
                        let metadata = ProviderJson.property "metadata" session

                        if Option.bind (ProviderJson.string MarkerKey) metadata <> Some Marker then
                            Ignore
                        elif ProviderJson.string "payment_status" session = Some "unpaid" then
                            Ignore
                        else
                            match
                                ProviderJson.string "id" session, Option.bind (ProviderJson.string UserKey) metadata
                            with
                            | Some sessionId, Some userId when
                                isSessionId sessionId
                                && not (String.IsNullOrWhiteSpace userId)
                                && userId.Length <= 500 -> Paid(sessionId, userId)
                            | _ -> Invalid
            with :? JsonException ->
                Invalid

    let checkoutFields origin (quote: PassCheckoutQuote) userId (analytics: PassAnalyticsIds) (attemptId: Guid) =
        [ "mode", "payment"
          "currency", "usd"
          "adaptive_pricing[enabled]", "false"
          "payment_method_types[0]", "card"
          "line_items[0][price]", quote.PriceId
          "line_items[0][quantity]", "1"
          "client_reference_id", userId
          "success_url", origin + "/app?pass_session={CHECKOUT_SESSION_ID}"
          "cancel_url", origin + "/app?pass_cancel=1"
          $"metadata[{MarkerKey}]", Marker
          $"metadata[{UserKey}]", userId
          $"metadata[{AttemptKey}]", attemptId.ToString("N")
          match analytics.ClientId with
          | Some id -> $"metadata[{AnalyticsClientKey}]", id
          | None -> ()
          match analytics.SessionId with
          | Some id -> $"metadata[{AnalyticsSessionKey}]", id
          | None -> () ]

    let idempotencyKey (userId: string) (attemptId: Guid) =
        SHA256.HashData(Encoding.UTF8.GetBytes($"pass:{attemptId:N}:{userId}"))
        |> Convert.ToHexString

type StripePassClient
    (httpClientFactory: IHttpClientFactory, options: StripePassOptions option, apiKey: string option) =
    let secret = options |> Option.map _.SecretKey |> Option.orElse apiKey

    let configure (request: HttpRequestMessage) =
        match secret with
        | None -> ()
        | Some key ->
            request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", key)
            request.Headers.Add("Stripe-Version", "2025-06-30.basil")

    let checkoutUrl session =
        ProviderJson.string "url" session
        |> Option.bind (fun url ->
            match Uri.TryCreate(url, UriKind.Absolute) with
            | true, uri when
                uri.Scheme = Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo = ""
                && uri.Host = "checkout.stripe.com" -> Some url
            | _ -> None)

    member _.PriceId = options |> Option.map _.PriceId |> Option.defaultValue ""

    member _.AppOrigin =
        options
        |> Option.map (fun config -> config.AppOrigin.GetLeftPart UriPartial.Authority)
        |> Option.defaultValue ""

    member _.GetOffer(ct: CancellationToken) =
        task {
            match options with
            | None -> return None
            | Some config ->
                use client = httpClientFactory.CreateClient("stripe-pass")
                use request = new HttpRequestMessage(HttpMethod.Get, "prices/" + Uri.EscapeDataString config.PriceId)
                configure request
                use! response = client.SendAsync(request, ct)

                if response.StatusCode = HttpStatusCode.NotFound then
                    return None
                else
                    response.EnsureSuccessStatusCode() |> ignore
                    use! body = response.Content.ReadAsStreamAsync(ct)
                    use! document = JsonDocument.ParseAsync(body, cancellationToken = ct)
                    let price = document.RootElement

                    match
                        ProviderJson.string "id" price,
                        ProviderJson.string "currency" price,
                        ProviderJson.string "type" price,
                        ProviderJson.string "billing_scheme" price,
                        ProviderJson.integer "unit_amount" price
                    with
                    | Some id, Some "usd", Some "one_time", Some "per_unit", Some amount when
                        id = config.PriceId && amount > 0L && ProviderJson.isTrue "active" price ->
                        return Some(amount, "USD")
                    | _ -> return None
        }

    member _.CreateCheckout
        (
            userId: string,
            quote: PassCheckoutQuote,
            analytics: PassAnalyticsIds,
            origin: string,
            attemptId: Guid,
            ct: CancellationToken
        )
        =
        task {
            match options with
            | None -> return Abandoned
            | Some config ->
                try
                    use client = httpClientFactory.CreateClient("stripe-pass")
                    let key = StripePass.idempotencyKey userId attemptId
                    let origin =
                        if String.IsNullOrWhiteSpace origin then
                            config.AppOrigin.GetLeftPart UriPartial.Authority
                        else
                            origin

                    use request = new HttpRequestMessage(HttpMethod.Post, "checkout/sessions")
                    configure request
                    request.Headers.Add("Idempotency-Key", key)

                    request.Content <-
                        new FormUrlEncodedContent(
                            StripePass.checkoutFields origin quote userId analytics attemptId
                            |> Seq.map System.Collections.Generic.KeyValuePair<string, string>
                        )

                    use! response = client.SendAsync(request, ct)
                    let code = int response.StatusCode

                    if
                        response.StatusCode = HttpStatusCode.Conflict
                        || response.StatusCode = HttpStatusCode.TooManyRequests
                        || code >= 500
                    then
                        return RetryLater
                    elif not response.IsSuccessStatusCode then
                        return Abandoned
                    else
                        use! body = response.Content.ReadAsStreamAsync(ct)
                        use! document = JsonDocument.ParseAsync(body, cancellationToken = ct)

                        match ProviderJson.string "id" document.RootElement, checkoutUrl document.RootElement with
                        | Some sessionId, Some url when StripePass.isSessionId sessionId ->
                            return Created(sessionId, url)
                        | _ -> return RetryLater
                with
                | :? HttpRequestException -> return RetryLater
                | :? TaskCanceledException -> return RetryLater
        }

    member _.InspectCheckout(sessionId: string, ct: CancellationToken) =
        task {
            match secret with
            | None -> return ViewUnknown
            | Some _ ->
                try
                    use client = httpClientFactory.CreateClient("stripe-pass")
                    let path =
                        "checkout/sessions/"
                        + Uri.EscapeDataString sessionId
                        + "?expand[]="
                        + Uri.EscapeDataString "payment_intent.latest_charge"
                    use request = new HttpRequestMessage(HttpMethod.Get, path)
                    configure request
                    use! response = client.SendAsync(request, ct)

                    if response.StatusCode = HttpStatusCode.NotFound || not response.IsSuccessStatusCode then
                        return ViewUnknown
                    else
                        use! body = response.Content.ReadAsStreamAsync(ct)
                        use! document = JsonDocument.ParseAsync(body, cancellationToken = ct)
                        return StripePass.checkoutView DateTimeOffset.UtcNow document.RootElement
                with
                | :? HttpRequestException -> return ViewUnknown
                | :? TaskCanceledException -> return ViewUnknown
        }

    member _.ExpireCheckout(sessionId: string, ct: CancellationToken) =
        task {
            match secret with
            | None -> return ()
            | Some _ ->
                use client = httpClientFactory.CreateClient("stripe-pass")
                use request =
                    new HttpRequestMessage(
                        HttpMethod.Post,
                        "checkout/sessions/" + Uri.EscapeDataString sessionId + "/expire"
                    )
                configure request
                use! response = client.SendAsync(request, ct)

                if response.IsSuccessStatusCode || response.StatusCode = HttpStatusCode.BadRequest then
                    return ()
                else
                    response.EnsureSuccessStatusCode() |> ignore
        }

type PassAnalyticsClient
    (httpClientFactory: IHttpClientFactory, options: PassAnalyticsOptions option) =

    let fallbackClientId (sessionId: string) =
        let hash = SHA256.HashData(Encoding.UTF8.GetBytes sessionId)
        let left = BinaryPrimitives.ReadUInt32BigEndian(ReadOnlySpan<byte>(hash, 0, 4))
        let right = BinaryPrimitives.ReadUInt32BigEndian(ReadOnlySpan<byte>(hash, 4, 4))
        $"{left}.{right}"

    member _.Enabled = options.IsSome

    member _.SendPurchase(purchase: PassPurchase, ct: CancellationToken) =
        task {
            match options with
            | None -> return invalidOp "Pass analytics is not configured."
            | Some config ->
                use client = httpClientFactory.CreateClient("pass-analytics")
                let measurementId = Uri.EscapeDataString config.MeasurementId
                let apiSecret = Uri.EscapeDataString config.ApiSecret
                let path = $"mp/collect?measurement_id={measurementId}&api_secret={apiSecret}"
                let value = decimal purchase.AmountMinor / 100M

                let attributed =
                    (purchase.AnalyticsClientId |> Option.bind StripePass.analyticsClientId),
                    (purchase.AnalyticsSessionId |> Option.bind StripePass.analyticsSessionId)

                let clientId, sessionId, unattributed =
                    match attributed with
                    | Some clientId, Some sessionId -> clientId, Some sessionId, false
                    | Some clientId, None -> clientId, None, true
                    | _ -> fallbackClientId purchase.SessionId, None, true

                let timestamp = purchase.PurchasedAt.ToUnixTimeMilliseconds() * 1000L
                let timestampValid =
                    let age = DateTimeOffset.UtcNow - purchase.PurchasedAt
                    age >= TimeSpan.Zero && age <= TimeSpan.FromHours 72.0

                use content =
                    JsonContent.Create(
                        {| client_id = clientId
                           timestamp_micros = if timestampValid then Nullable timestamp else Nullable()
                           events =
                            [| {| name = "purchase"
                                  ``params`` =
                                   {| transaction_id = purchase.SessionId
                                      currency = purchase.Currency.ToUpperInvariant()
                                      value = value
                                      engagement_time_msec = 1
                                      session_id = sessionId |> Option.toObj
                                      unattributed = unattributed
                                      items =
                                       [| {| item_id = "delta_resume_30_day_pass"
                                             item_name = "30-Day Pass"
                                             price = value
                                             quantity = 1 |} |] |} |} |] |}
                    )

                use! response = client.PostAsync(path, content, ct)
                response.EnsureSuccessStatusCode() |> ignore
        }

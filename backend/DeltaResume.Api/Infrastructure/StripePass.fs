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
open DeltaResume.Application

type StripePassOptions =
    { SecretKey: string
      PriceId: string
      AppOrigin: Uri }

type PassAnalyticsOptions =
    { MeasurementId: string
      ApiSecret: string }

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
    | Paid of PassPurchase

module StripePass =
    [<Literal>]
    let private Marker = "delta-resume-30-day-pass-v1"

    [<Literal>]
    let private MarkerKey = "delta_resume_product"

    [<Literal>]
    let private UserKey = "delta_resume_user_id"

    [<Literal>]
    let private AnalyticsClientKey = "analytics_client_id"

    let private signatureTolerance = TimeSpan.FromMinutes 5.0
    let private sessionPattern = Regex(@"\Acs_(?:test|live)_[A-Za-z0-9]{1,240}\z", RegexOptions.CultureInvariant)
    let private clientIdPattern = Regex(@"\A[0-9]{1,20}\.[0-9]{1,20}\z", RegexOptions.CultureInvariant)

    let isSessionId (value: string) =
        not (isNull value) && value.Length <= 248 && sessionPattern.IsMatch value

    let analyticsClientId (value: string) =
        if not (isNull value) && value.Length <= 41 && clientIdPattern.IsMatch value then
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
                        elif ProviderJson.string "object" session <> Some "checkout.session"
                             || ProviderJson.string "mode" session <> Some "payment"
                             || ProviderJson.string "status" session <> Some "complete"
                             || not (onlyCard session) then
                            Invalid
                        elif ProviderJson.string "payment_status" session = Some "unpaid" then
                            Ignore
                        elif ProviderJson.string "payment_status" session <> Some "paid" then
                            Invalid
                        else
                            match
                                ProviderJson.string "id" session,
                                Option.bind (ProviderJson.string UserKey) metadata,
                                ProviderJson.integer "amount_total" session,
                                ProviderJson.string "currency" session,
                                ProviderJson.integer "created" event
                            with
                            | Some sessionId, Some userId, Some amount, Some "usd", Some created when
                                isSessionId sessionId
                                && not (String.IsNullOrWhiteSpace userId)
                                && userId.Length <= 500
                                && amount > 0L
                                && created > 0L
                                && created <= (now + signatureTolerance).ToUnixTimeSeconds() ->
                                Paid
                                    { SessionId = sessionId
                                      UserId = userId
                                      PurchasedAt = DateTimeOffset.FromUnixTimeSeconds created
                                      AmountMinor = amount
                                      Currency = "USD"
                                      AnalyticsClientId =
                                        metadata
                                        |> Option.bind (ProviderJson.string AnalyticsClientKey)
                                        |> Option.bind analyticsClientId }
                            | _ -> Invalid
            with :? JsonException ->
                Invalid

    let checkoutFields (options: StripePassOptions) userId clientId =
        let origin = options.AppOrigin.GetLeftPart UriPartial.Authority

        [ "mode", "payment"
          "currency", "usd"
          "adaptive_pricing[enabled]", "false"
          "payment_method_types[0]", "card"
          "line_items[0][price]", options.PriceId
          "line_items[0][quantity]", "1"
          "success_url", origin + "/app?pass_session={CHECKOUT_SESSION_ID}"
          "cancel_url", origin + "/app?pass_cancel=1"
          $"metadata[{MarkerKey}]", Marker
          $"metadata[{UserKey}]", userId
          match clientId with
          | Some id -> $"metadata[{AnalyticsClientKey}]", id
          | None -> () ]

    let idempotencyKey (userId: string) (attemptId: Guid) =
        SHA256.HashData(Encoding.UTF8.GetBytes($"pass:{attemptId:N}:{userId}"))
        |> Convert.ToHexString

type StripePassClient(httpClientFactory: IHttpClientFactory, options: StripePassOptions option) =
    let configure (config: StripePassOptions) (request: HttpRequestMessage) =
        request.Headers.Authorization <- AuthenticationHeaderValue("Bearer", config.SecretKey)
        request.Headers.Add("Stripe-Version", "2025-06-30.basil")

    let checkoutUrl session =
        ProviderJson.string "url" session
        |> Option.bind (fun url ->
            match Uri.TryCreate(url, UriKind.Absolute) with
            | true, uri when
                uri.Scheme = Uri.UriSchemeHttps && uri.IsDefaultPort && uri.UserInfo = ""
                && uri.Host = "checkout.stripe.com" -> Some url
            | _ -> None)

    member _.GetOffer(ct: CancellationToken) =
        task {
            match options with
            | None -> return None
            | Some config ->
                use client = httpClientFactory.CreateClient("stripe-pass")
                use request = new HttpRequestMessage(HttpMethod.Get, "prices/" + Uri.EscapeDataString config.PriceId)
                configure config request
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

    member _.CreateCheckout(userId: string, clientId: string option, attemptId: Guid, ct: CancellationToken) =
        task {
            match options with
            | None -> return None
            | Some config ->
                use client = httpClientFactory.CreateClient("stripe-pass")
                let key = StripePass.idempotencyKey userId attemptId

                let send () =
                    task {
                        use request = new HttpRequestMessage(HttpMethod.Post, "checkout/sessions")
                        configure config request
                        request.Headers.Add("Idempotency-Key", key)

                        request.Content <-
                            new FormUrlEncodedContent(
                                StripePass.checkoutFields config userId clientId
                                |> Seq.map System.Collections.Generic.KeyValuePair<string, string>
                            )

                        use! response = client.SendAsync(request, ct)
                        response.EnsureSuccessStatusCode() |> ignore
                        use! body = response.Content.ReadAsStreamAsync(ct)
                        use! document = JsonDocument.ParseAsync(body, cancellationToken = ct)

                        match ProviderJson.string "id" document.RootElement, checkoutUrl document.RootElement with
                        | Some sessionId, Some url when StripePass.isSessionId sessionId -> return sessionId, url
                        | _ -> return raise (InvalidOperationException("Stripe returned an invalid checkout session."))
                    }

                let! session =
                    task {
                        try
                            return! send ()
                        with
                        | :? HttpRequestException as ex when not ex.StatusCode.HasValue || int ex.StatusCode.Value >= 500 ->
                            return! send ()
                        | :? OperationCanceledException when not ct.IsCancellationRequested ->
                            return! send ()
                    }

                return Some session
        }

    member _.ResumeCheckout(sessionId: string, ct: CancellationToken) =
        task {
            match options with
            | None -> return Some CheckoutUnavailable
            | Some config ->
                use client = httpClientFactory.CreateClient("stripe-pass")
                use request = new HttpRequestMessage(HttpMethod.Get, "checkout/sessions/" + Uri.EscapeDataString sessionId)
                configure config request
                use! response = client.SendAsync(request, ct)
                response.EnsureSuccessStatusCode() |> ignore
                use! body = response.Content.ReadAsStreamAsync(ct)
                use! document = JsonDocument.ParseAsync(body, cancellationToken = ct)
                let session = document.RootElement

                match ProviderJson.string "status" session, checkoutUrl session with
                | Some "open", Some url -> return Some(CheckoutReady url)
                | Some "complete", _ -> return Some CheckoutPending
                | Some "expired", _ -> return None
                | _ -> return raise (InvalidOperationException("Stripe returned an unexpected checkout status."))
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

                use content =
                    JsonContent.Create(
                        {| client_id =
                            purchase.AnalyticsClientId
                            |> Option.bind StripePass.analyticsClientId
                            |> Option.defaultWith (fun () -> fallbackClientId purchase.SessionId)
                           events =
                            [| {| name = "purchase"
                                  ``params`` =
                                   {| transaction_id = purchase.SessionId
                                      currency = purchase.Currency.ToUpperInvariant()
                                      value = value
                                      items =
                                       [| {| item_id = "delta_resume_30_day_pass"
                                             item_name = "30-Day Pass"
                                             price = value
                                             quantity = 1 |} |] |} |} |] |}
                    )

                use! response = client.PostAsync(path, content, ct)
                response.EnsureSuccessStatusCode() |> ignore
        }

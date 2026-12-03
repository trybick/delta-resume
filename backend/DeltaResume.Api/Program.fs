module DeltaResume.Program

open System
open System.Net.Http
open System.Threading.Tasks
open System.Text.Json
open System.Text.Json.Serialization
open Giraffe
open Microsoft.AspNetCore.Authentication.JwtBearer
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.ResponseCompression
open Microsoft.Extensions.Caching.Memory
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open Npgsql
open DeltaResume.Api
open DeltaResume.Application
open DeltaResume.Infrastructure

module private Database =
    let normalizeConnectionString (value: string) =
        if not (value.Contains "://") then
            value
        else
            let uri = Uri(value.Replace("postgres://", "postgresql://"))
            let userInfo = uri.UserInfo.Split([| ':' |], 2)

            let builder =
                NpgsqlConnectionStringBuilder(
                    Host = uri.Host,
                    Port = (if uri.Port > 0 then uri.Port else 5432),
                    Database = uri.AbsolutePath.TrimStart('/'),
                    Username = Uri.UnescapeDataString(userInfo[0])
                )

            if userInfo.Length > 1 then
                builder.Password <- Uri.UnescapeDataString(userInfo[1])

            let query = uri.Query.TrimStart '?'

            if not (String.IsNullOrEmpty query) then
                for pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries) do
                    let parts = pair.Split([| '=' |], 2)
                    let key = Uri.UnescapeDataString(parts[0].Replace('+', ' '))

                    if not (String.IsNullOrEmpty key) then
                        let paramValue =
                            if parts.Length > 1 then
                                Uri.UnescapeDataString(parts[1].Replace('+', ' '))
                            else
                                ""

                        builder.[key] <- paramValue

            builder.ConnectionString

    let connectionStringFromEnvironment () =
        Environment.GetEnvironmentVariable "DATABASE_URL"
        |> Option.ofObj
        |> Option.filter (String.IsNullOrWhiteSpace >> not)
        |> Option.map normalizeConnectionString
        |> Option.defaultValue "Host=localhost;Database=deltaresume"

module private EnvironmentValues =
    let read name =
        Environment.GetEnvironmentVariable(name)
        |> Option.ofObj
        |> Option.filter (String.IsNullOrWhiteSpace >> not)
        |> Option.map (fun value -> value.Trim())

[<EntryPoint>]
let main args =
    DotNetEnv.Env.Load() |> ignore

    let connectionString = Database.connectionStringFromEnvironment ()

    Schema.init connectionString

    let clerkAuthority =
        Environment.GetEnvironmentVariable "CLERK_FRONTEND_API_URL"
        |> Option.ofObj
        |> Option.filter (String.IsNullOrWhiteSpace >> not)
        |> Option.map (fun url -> url.TrimEnd '/')

    let clerkSecretKey =
        Environment.GetEnvironmentVariable "CLERK_SECRET_KEY"
        |> Option.ofObj
        |> Option.filter (String.IsNullOrWhiteSpace >> not)

    let corsOrigins =
        Environment.GetEnvironmentVariable "CORS_ORIGINS"
        |> Option.ofObj
        |> Option.filter (String.IsNullOrWhiteSpace >> not)
        |> Option.map (fun value ->
            value.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries))
        |> Option.defaultValue [| "http://localhost:5200" |]

    let builder = WebApplication.CreateBuilder(args)

    builder.WebHost.ConfigureKestrel(fun options ->
        options.Limits.MaxRequestBodySize <- Nullable BodySizeLimit.maxRequestBodyBytes)
    |> ignore

    let runningLocally = LocalDev.isRunningLocally ()

    if runningLocally then
        eprintfn "Warning: BACKEND_RUNNING_LOCALLY is set; rate limiting is off and guest credits are unlimited."

    let sentryDsn =
        Environment.GetEnvironmentVariable "SENTRY_DSN"
        |> Option.ofObj
        |> Option.filter (String.IsNullOrWhiteSpace >> not)

    match sentryDsn with
    | Some dsn ->
        builder.WebHost.UseSentry(fun (options: Sentry.AspNetCore.SentryAspNetCoreOptions) ->
            options.Dsn <- dsn
            options.SendDefaultPii <- false
            options.TracesSampleRate <- 0.1
            options.Environment <- if runningLocally then "development" else "production")
        |> ignore
    | None -> ()

    builder.Services.AddGiraffe() |> ignore

    builder.Services.AddResponseCompression(fun options ->
        options.EnableForHttps <- true)
    |> ignore

    match clerkAuthority with
    | Some authority ->
        builder.Services
            .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
            .AddJwtBearer(fun options ->
                options.Authority <- authority
                options.MapInboundClaims <- false
                options.TokenValidationParameters.ValidateAudience <- false
                options.TokenValidationParameters.ValidIssuer <- authority
                options.Events <-
                    JwtBearerEvents(
                        OnTokenValidated =
                            fun context ->
                                let allowed =
                                    context.HttpContext.RequestServices.GetService<IdentityOptions>()
                                    |> Option.ofObj
                                    |> Option.map _.AuthorizedParties
                                    |> Option.defaultValue []

                                let azp =
                                    if isNull context.Principal then
                                        None
                                    else
                                        Identity.tryGetAuthorizedParty context.Principal

                                if Identity.authorizedPartyIsAllowed azp allowed then
                                    Task.CompletedTask
                                else
                                    context.Fail("Invalid authorized party")
                                    Task.CompletedTask
                    ))
        |> ignore

        if clerkSecretKey.IsNone then
            eprintfn "Warning: CLERK_SECRET_KEY is not set; lifetime-free Pro entitlements from public metadata are disabled."
    | None ->
        eprintfn "Warning: CLERK_FRONTEND_API_URL is not set; all requests are treated as guests."

    builder.Services.AddCors(fun options ->
        options.AddDefaultPolicy(fun policy ->
            policy.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod() |> ignore))
    |> ignore

    builder.Services.AddMemoryCache() |> ignore

    builder.Services
        .AddHttpClient("clerk", fun client -> client.Timeout <- TimeSpan.FromSeconds 10.0)
    |> ignore

    let passEnvironment = PassConfiguration.fromValues EnvironmentValues.read

    for warning in passEnvironment.Warnings do
        eprintfn "Warning: %s" warning

    builder.Services
        .AddHttpClient("stripe-pass", fun client ->
            client.BaseAddress <- Uri("https://api.stripe.com/v1/")
            client.Timeout <- TimeSpan.FromSeconds 8.0)
        .ConfigurePrimaryHttpMessageHandler(fun () ->
            new HttpClientHandler(AllowAutoRedirect = false) :> HttpMessageHandler)
    |> ignore

    builder.Services
        .AddHttpClient("pass-analytics", fun client ->
            client.BaseAddress <- Uri("https://www.google-analytics.com/")
            client.Timeout <- TimeSpan.FromSeconds 8.0)
        .ConfigurePrimaryHttpMessageHandler(fun () ->
            new HttpClientHandler(AllowAutoRedirect = false) :> HttpMessageHandler)
        .RemoveAllLoggers()
    |> ignore

    builder.Services.AddSingleton<PassWebhookOptions>({ SigningSecret = passEnvironment.WebhookSecret }) |> ignore
    builder.Services.AddSingleton<StripePassClient>(fun provider ->
        StripePassClient(
            provider.GetRequiredService<IHttpClientFactory>(),
            passEnvironment.Selling,
            passEnvironment.StripeSecret
        ))
    |> ignore

    builder.Services.AddSingleton<PassAnalyticsClient>(fun provider ->
        PassAnalyticsClient(provider.GetRequiredService<IHttpClientFactory>(), passEnvironment.Analytics))
    |> ignore

    let jsonOptions =
        JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase)

    jsonOptions.Converters.Add(JsonFSharpConverter())

    builder.Services.AddSingleton<Json.ISerializer>(Json.Serializer(jsonOptions))
    |> ignore

    builder.Services.AddSingleton<HttpClient>(fun _ -> new HttpClient(Timeout = TimeSpan.FromSeconds 120.0))
    |> ignore

    builder.Services.AddSingleton<ClerkUsers>(fun provider ->
        ClerkUsers(
            provider.GetRequiredService<IHttpClientFactory>(),
            provider.GetRequiredService<IMemoryCache>(),
            provider.GetRequiredService<ILogger<ClerkUsers>>(),
            clerkSecretKey
        ))
    |> ignore

    builder.Services.AddSingleton<TailoringEngine>(fun provider ->
        AnthropicEngine(
            provider.GetRequiredService<HttpClient>(),
            provider.GetRequiredService<ILogger<AnthropicEngine>>()
        )
        :> TailoringEngine)
    |> ignore

    builder.Services.AddSingleton<CoverLetterEngine>(fun provider ->
        AnthropicCoverLetterEngine(
            provider.GetRequiredService<HttpClient>(),
            provider.GetRequiredService<ILogger<AnthropicCoverLetterEngine>>()
        )
        :> CoverLetterEngine)
    |> ignore

    builder.Services.AddSingleton<TailoringService>() |> ignore

    builder.Services.AddSingleton<PdfConverter>() |> ignore

    builder.Services.AddSingleton<CreditStore>(fun _ -> PostgresCreditStore(connectionString) :> CreditStore)
    |> ignore

    builder.Services.AddSingleton<PostgresPassStore>(fun _ -> PostgresPassStore(connectionString))
    |> ignore

    builder.Services.AddSingleton<DatabaseHealthCheck>(DatabaseHealthCheck(connectionString))
    |> ignore

    let passOrigin =
        passEnvironment.Selling
        |> Option.map (fun selling -> selling.AppOrigin.GetLeftPart UriPartial.Authority)

    let identityOptions =
        { IdentityOptions.fromEnvironment () with
            AuthorizedParties =
                [ yield! corsOrigins
                  match passOrigin with
                  | Some origin -> yield origin
                  | None -> () ]
                |> List.distinct }

    builder.Services.AddSingleton<IdentityOptions>(identityOptions) |> ignore

    builder.Services.AddSingleton<RateLimiters>(fun _ -> RateLimiters(identityOptions, runningLocally))
    |> ignore

    builder.Services.AddSingleton<CreditService>(fun provider ->
        CreditService(provider.GetRequiredService<CreditStore>(), identityOptions))
    |> ignore

    builder.Services.AddSingleton<SavedResumeRepository>(fun _ ->
        PostgresSavedResumeRepository(connectionString) :> SavedResumeRepository)
    |> ignore

    builder.Services.AddSingleton<UserSettingsRepository>(fun _ ->
        PostgresUserSettingsRepository(connectionString) :> UserSettingsRepository)
    |> ignore

    builder.Services.AddSingleton<SavedResumeService>(fun provider ->
        SavedResumeService(provider.GetRequiredService<SavedResumeRepository>(), identityOptions))
    |> ignore

    builder.Services.AddSingleton<TailorRunRepository>(fun _ ->
        PostgresTailorRunRepository(connectionString) :> TailorRunRepository)
    |> ignore

    builder.Services.AddSingleton<TailorRunService>(fun provider ->
        TailorRunService(provider.GetRequiredService<TailorRunRepository>(), identityOptions))
    |> ignore

    let app = builder.Build()

    app.UseCors() |> ignore
    app.UseResponseCompression() |> ignore

    if Option.isSome sentryDsn then
        app.UseSentryTracing() |> ignore

    if Option.isSome clerkAuthority then
        app.UseAuthentication() |> ignore

    app |> BodySizeLimit.useBodySizeLimit jsonOptions |> ignore

    app.UseGiraffe Routes.webApp

    let port =
        Environment.GetEnvironmentVariable "PORT"
        |> Option.ofObj
        |> Option.defaultValue "5100"

    app.Run($"http://0.0.0.0:{port}")
    0

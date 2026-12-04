namespace DeltaResume.Application

open System
open System.Threading
open System.Threading.Tasks
open DeltaResume.Domain

type EngineProposal =
    { Summary: string
      Changes: ProposedChange list
      Requirements: JobRequirement list
      Document: ResumeDocument option }

type LlmUsage =
    { InputTokens: int
      OutputTokens: int }

type EngineOutcome =
    { Result: Result<EngineProposal, string>
      Usage: LlmUsage option }

type TailoringEngine =
    abstract member ProposeChanges:
        bullets: BulletLine list *
        jobDescription: string *
        existingDocument: ResumeDocument option *
        cancellationToken: CancellationToken ->
            Task<EngineOutcome>

type CoverLetterDraft =
    { JobTitle: string
      CompanyName: string
      Letter: string }

type CoverLetterLength =
    | Short
    | Standard
    | Long

module CoverLetterLength =
    let toString (length: CoverLetterLength) : string =
        match length with
        | Short -> "short"
        | Standard -> "standard"
        | Long -> "long"

    let tryParse (value: string) : CoverLetterLength option =
        match value with
        | "short" -> Some Short
        | "standard" -> Some Standard
        | "long" -> Some Long
        | _ -> None

type CoverLetterTone =
    | Professional
    | Friendly
    | Enthusiastic
    | Formal

module CoverLetterTone =
    let toString (tone: CoverLetterTone) : string =
        match tone with
        | Professional -> "professional"
        | Friendly -> "friendly"
        | Enthusiastic -> "enthusiastic"
        | Formal -> "formal"

    let tryParse (value: string) : CoverLetterTone option =
        match value with
        | "professional" -> Some Professional
        | "friendly" -> Some Friendly
        | "enthusiastic" -> Some Enthusiastic
        | "formal" -> Some Formal
        | _ -> None

type CoverLetterSettings =
    { Length: CoverLetterLength
      Tone: CoverLetterTone }

type UserSettings =
    { CoverLetter: CoverLetterSettings }

module UserSettings =
    let defaults: UserSettings =
        { CoverLetter =
            { Length = Standard
              Tone = Professional } }

type UserSettingsRepository =
    abstract member Get: ownerKey: OwnerKey -> Task<UserSettings option>
    abstract member Upsert: ownerKey: OwnerKey * settings: UserSettings -> Task<unit>

type CoverLetterOutcome =
    { Result: Result<CoverLetterDraft, string>
      Usage: LlmUsage option }

type CoverLetterEngine =
    abstract member GenerateCoverLetter:
        resumeText: string *
        jobDescription: string *
        candidateName: string option *
        settings: CoverLetterSettings *
        cancellationToken: CancellationToken ->
            Task<CoverLetterOutcome>

type CreditPlan =
    | GuestPlan
    | FreePlan
    | ProPlan
    | PassPlan

module CreditPlan =
    let toString (plan: CreditPlan) : string =
        match plan with
        | GuestPlan -> "guest"
        | FreePlan -> "free"
        | ProPlan -> "pro"
        | PassPlan -> "pass"

    let creditLimit (plan: CreditPlan) : int =
        match plan with
        | GuestPlan -> 1
        | FreePlan -> 4
        | PassPlan
        | ProPlan -> 100

    let freeAccountTotal : int = creditLimit FreePlan

    let extraFreeRunsAfterSignup : int = creditLimit FreePlan - creditLimit GuestPlan

    let savedResumeLimit (plan: CreditPlan) : int =
        match plan with
        | GuestPlan
        | PassPlan
        | FreePlan -> 1
        | ProPlan -> 10

    let historyVisibleLimit (plan: CreditPlan) : int option =
        match plan with
        | GuestPlan -> Some 0
        | PassPlan
        | FreePlan -> Some 3
        | ProPlan -> None

type CreditFeature =
    | Tailor

module CreditFeature =
    let toString (feature: CreditFeature) : string =
        match feature with
        | Tailor -> "tailor"

type CreditUsageStatus =
    | Recorded
    | Refunded

module CreditUsageStatus =
    let toString (status: CreditUsageStatus) : string =
        match status with
        | Recorded -> "recorded"
        | Refunded -> "refunded"

    [<Literal>]
    let RecordedValue = "recorded"

    [<Literal>]
    let RefundedValue = "refunded"

type UsagePeriod =
    | Lifetime
    | Cycle of label: string
    | PassPeriod of sessionId: string

module UsagePeriod =
    let toString (period: UsagePeriod) : string =
        match period with
        | Lifetime -> "lifetime"
        | Cycle label -> label
        | PassPeriod sessionId -> "pass:" + sessionId

    /// Fallback when we have no real billing anchor (e.g. Clerk billing lookup
    /// failed). Resets on the 1st of the calendar month rather than the user's
    /// actual signup/subscription day.
    let currentCalendarMonth () : UsagePeriod =
        Cycle("calendar:" + DateTime.UtcNow.ToString "yyyy-MM")

    /// A subscription's current billing period start, as reported by Clerk. Clerk
    /// itself advances this value at renewal, so using it directly (rather than
    /// recomputing month boundaries) keeps credit resets in sync with real billing.
    let ofSubscriptionPeriodStart (periodStart: DateTimeOffset) : UsagePeriod =
        Cycle("sub:" + periodStart.ToString "yyyy-MM-ddTHH:mm:ssZ")

    /// For pro access without a real subscription (e.g. lifetime-free grants),
    /// anchor the monthly reset to the day-of-month the user signed up on -
    /// e.g. signing up Jan 15th resets credits on the 15th of every month -
    /// instead of resetting on the 1st of the calendar month.
    let ofSignupAnchor (signedUpAt: DateTimeOffset) : UsagePeriod =
        let now = DateTimeOffset.UtcNow
        let monthsElapsed = (now.Year - signedUpAt.Year) * 12 + (now.Month - signedUpAt.Month)
        let candidateStart = signedUpAt.AddMonths monthsElapsed

        let cycleStart =
            if candidateStart > now then
                signedUpAt.AddMonths(monthsElapsed - 1)
            else
                candidateStart

        Cycle("anchor:" + cycleStart.ToString "yyyy-MM-ddTHH:mm:ssZ")

type OperationId = OperationId of Guid

module OperationId =
    let create () = OperationId(Guid.NewGuid())

    let value (OperationId id) = id

/// One way of counting past spends toward a limit. A spend is allowed only while
/// every applicable counter is under the limit.
type CreditCounter =
    | ByUser of userId: string * period: UsagePeriod
    /// Lifetime spends from this device, by guests and free users alike.
    | ByFingerprint of fingerprint: string
    /// Lifetime guest spends from this IP; signed-in spends don't count.
    | ByGuestIp of ipHash: string

type CreditCharge =
    { UserId: string option
      Period: UsagePeriod
      Email: string option
      Plan: CreditPlan
      Feature: CreditFeature
      IpHash: string
      Fingerprint: string option
      UserAgent: string option
      RunId: Guid option }

type CreditSpendResult =
    | SpendRecorded of OperationId
    | SpendExhausted

type CreditUsageOutcome =
    { InputTokens: int option
      OutputTokens: int option
      DurationMs: int }

type PassPurchase =
    { SessionId: string
      UserId: string
      PurchasedAt: DateTimeOffset
      AmountMinor: int64
      Currency: string
      AnalyticsClientId: string option
      AnalyticsSessionId: string option }

module PassPurchase =
    let expiresAt (purchase: PassPurchase) = purchase.PurchasedAt.AddDays(30.)

type PassCheckoutQuote =
    { PriceId: string
      AmountMinor: int64 }

type PassAnalyticsIds =
    { ClientId: string option
      SessionId: string option }

type StripeCheckoutView =
    | ViewOpen of url: string
    | ViewPaid of PassPurchase
    | ViewPendingPayment
    | ViewExpired
    | ViewUnknown

type PassCreateResult =
    | Created of sessionId: string * url: string
    | RetryLater
    | Abandoned

type PassCheckoutOps =
    { Inspect: string -> Task<StripeCheckoutView>
      Create: Guid * PassCheckoutQuote * PassAnalyticsIds * string -> Task<PassCreateResult>
      Expire: string -> Task<unit> }

type CreditStore =
    abstract member FindActivePass:
        userId: string * now: DateTimeOffset * cancellationToken: CancellationToken ->
            Task<(string * DateTimeOffset) option>

    abstract member CountUsage:
        counters: CreditCounter list * cancellationToken: CancellationToken -> Task<int>

    abstract member TryRecordUsage:
        charge: CreditCharge * counters: CreditCounter list * creditLimit: int * cancellationToken: CancellationToken ->
            Task<CreditSpendResult>

    abstract member MarkRefunded:
        operationId: OperationId * cancellationToken: CancellationToken -> Task<unit>

    abstract member RecordResumeOutcome:
        operationId: OperationId * outcome: CreditUsageOutcome * cancellationToken: CancellationToken -> Task<unit>

    abstract member RecordCoverLetterOutcome:
        runId: Guid * outcome: CreditUsageOutcome * cancellationToken: CancellationToken -> Task<unit>

type SavedResumeRepository =
    abstract member ListByOwner: ownerKey: OwnerKey -> Task<SavedResume list>
    abstract member FindByHash: ownerKey: OwnerKey * contentHash: string -> Task<SavedResume option>
    abstract member Insert: resume: SavedResume -> Task<unit>
    abstract member UpdateMetadata:
        id: SavedResumeId *
        ownerKey: OwnerKey *
        email: string option *
        document: ResumeDocument option *
        layout: string option ->
            Task<unit>
    abstract member Rename: id: SavedResumeId * ownerKey: OwnerKey * name: string -> Task<bool>
    abstract member Delete: id: SavedResumeId * ownerKey: OwnerKey -> Task<bool>
    abstract member DeleteLeastRecentlyUsed: ownerKey: OwnerKey * keepCount: int -> Task<unit>

type TailorRunRecord =
    { Id: Guid
      OwnerKey: OwnerKey
      SavedResumeId: Guid option
      ResumeName: string
      CompanyName: string option
      JobTitle: string option
      JobDescription: string
      ResumeText: string
      ResultJson: string
      CoverLetterJson: string option
      DecisionsJson: string
      CreatedAt: DateTimeOffset
      UpdatedAt: DateTimeOffset }

type TailorRunRepository =
    abstract member GetById: id: Guid * ownerKey: OwnerKey -> Task<TailorRunRecord option>
    abstract member ListByOwner: ownerKey: OwnerKey -> Task<TailorRunRecord list>
    abstract member Upsert: record: TailorRunRecord -> Task<unit>
    abstract member UpsertCoverLetter:
        id: Guid *
        ownerKey: OwnerKey *
        coverLetterJson: string *
        companyName: string option *
        jobTitle: string option ->
            Task<unit>
    abstract member UpdateDecisions: id: Guid * ownerKey: OwnerKey * decisionsJson: string -> Task<bool>
    abstract member Delete: id: Guid * ownerKey: OwnerKey -> Task<bool>

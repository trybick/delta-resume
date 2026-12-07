# Delta Resume pricing plan

Give new users one guest run and one more after signup. When they try to tailor a third application, offer 10 more runs for $9 once, or Pro for $19/month. The goal is to get more people to make a first purchase without losing more subscription revenue than the packs bring in.

## What the customer sees

[mockup.html](mockup.html) shows the out-of-runs dialog and the landing pricing. Open it in a browser.

1. A guest can tailor one resume and get the matching cover letter. After that run, say: "Create a free account for one more run and DOCX or PDF export." Let them export the result they already made without spending another run.
2. A free account gets two runs total, not two on top of the guest run. Someone who signs up before tailoring gets both. Show the remaining count after each run. Don't interrupt the second result with checkout.
3. On the next tailor attempt at zero balance, open one dialog with two cards side by side. They stack on a phone. The pack comes first, titled **10 runs**, priced "$9 one-time", with the button **Get 10 runs**. Copy: "10 tailored resumes, each with a cover letter. Pay once. Runs never expire." Pack runs stack across purchases and don't unlock Pro features. That includes history, so a pack buyer still sees only their last three applications. Keep that limit as a reason to go Pro, but say it on the card with "Same features as your free account." A fourth result going missing with no warning is a refund request.
4. The second card is **Pro · $19/month** with its own **Subscribe to Pro** button, so choosing Pro doesn't cost a second click. Pro keeps its 100 runs per month, full requirements list, draft bullets, cover letter controls, and full history. Select monthly by default; keep annual available at the current $14/month billed annually. A click on "Upgrade to Pro" or a locked Pro feature should open Pro directly, not the pack.
5. A Pro subscriber who uses all 100 runs sees the pack card alone, with the date the allowance resets. Today that dialog closes itself for Pro accounts, and the tailor form tells them to subscribe to the plan they already have.

Update the landing pricing, FAQ, signup and export prompts, header balance, and out-of-credits message together. The API owns the free allowance. Replace the frontend fallbacks of four total or three extra, including singular copy for "one more run."

On the landing page the pack is a third card between Free and Pro, in price order. A visitor worried about a subscription should see "$9 one-time" before they see "$19/month", and before they leave. On a phone the pack stacks above Pro. Label it "No subscription" and give it no buy button. Its last line says the pack is offered in the app when the free runs are gone. The section intro names the pack too.

Say "runs" everywhere a customer reads a balance. The header, tailor button, and out-of-credits message say "credits" today, and "Get 10 runs" followed by a badge reading "10 credits" looks like two different things. The header shows one number, the included allowance plus pack runs. The tooltip splits it.

The terms only describe subscriptions, and the privacy policy names Clerk as the one payment processor. Add a line to each for one-time pack purchases through Stripe.

## Why start with one pack

The [30-day pass proposal](https://github.com/trybick/delta-resume/pull/15) recommends $24 for 100 expiring runs without Pro features. One month of Pro costs $19. Set the pass aside. The $9 pack answers a different question: will someone pay a smaller amount to finish a shortlist without subscribing?

Keep **30 runs for $20** as a follow-up, not a launch offer. That would lower the price from $0.90 to about $0.67 per run. It could suit someone applying over several months, but someone applying this month can get 100 runs and all Pro features for $1 less. Look for repeat $9 purchases or requests for a larger pack before adding a second fixed price. No quantity slider needed.

## How to build it

- **Clerk** stays responsible for sign-in and recurring Pro billing. [Clerk Billing](https://clerk.com/docs/guides/billing/overview) sells subscriptions. A pack is a purchase, not a new Clerk plan.
- **Stripe Checkout** collects the one-time payment. The F# API creates a hosted checkout for the signed-in Clerk user using the server's $9 Stripe Price. Use the official Stripe .NET SDK for checkout and webhook verification. Don't grant runs on a browser redirect. Hosted checkout leaves the app right after the customer pasted a job description. Save the resume and job description to `sessionStorage` before the redirect and restore them on return. `pendingRunStash` only covers finished runs.
- **PostgreSQL** owns the balance. On a verified paid session, check the account and actual purchased line item, then record the session ID, user ID, amount, and number of runs. A unique session ID makes repeat webhook deliveries harmless. Keep the mapping for previously offered Price IDs so a price change can't strand a paid checkout. The browser refreshes credits on return; closing the tab must not lose a purchase. The webhook can land after the customer does, so poll the balance for a few seconds and show "Confirming payment" instead of reopening the paywall.
- Reuse the existing credit usage and failed-run refund paths. Keep free, pack, and Pro usage distinct. Spend the included allowance before pack credits. Keep unused pack credits when someone subscribes or cancels; don't silently draw from them when Pro runs out. When a Pro allowance hits zero and pack runs remain, the tailor button reads "Use a pack run" so the spend is visible. A failed tailor restores the same credit it spent. Concurrent requests must not spend the last credit twice.
- Handle pack refunds and disputes by hand at launch. No automatic revocation of runs.
- The 30-day pass PR already has Stripe session creation, webhook verification, and an idempotent insert keyed on session ID. Lift those instead of writing them again.

The free-limit and monthly-default changes are small. The work in packs is getting payment, grant, and spend to agree through retries. No expiry timers, 30-day windows, or pass renewal rules are needed.

## Implementation notes

Build this in two phases. Phase A has no Stripe in it and can ship alone. Rollout step 4 belongs to neither phase.

**Phase A, limits and copy.**

- `CreditPlan.creditLimit FreePlan` in `Ports.fs` goes from 4 to 2. `freeAccountTotal` and `extraFreeRunsAfterSignup` follow from it.
- Remove the frontend fallbacks: `?? 4` in `api.ts`, `App.tsx`, and `TailorForm.tsx`, and `: 3` in `PaywallModal.tsx`. Fix the plural copy that now reads "1 more free runs".
- `ProPlanShowcase` starts on `'month'`. `UpgradeHoverCard` shows the monthly price first.
- Change "credits" to "runs" in `useCredits.ts`, `AppHeader.tsx`, `TailorForm.tsx`, the `freeTrialLabel` in `App.tsx`, `PaywallModal.tsx`, `ProPlanShowcase.tsx`, `LandingStrip.tsx`, and the two 402 messages in `Handlers.fs`. Internal names like `CreditStatus` stay.

**Phase B, packs.**

There is no stored balance today. Remaining runs are the plan limit minus a count of `credit_usage` rows. Packs keep that shape.

- New table `pack_purchases`, created in `Schema.init` with the others. Columns are `session_id TEXT PRIMARY KEY`, `user_id TEXT NOT NULL`, `runs INTEGER NOT NULL`, `amount_cents INTEGER NOT NULL`, `price_id TEXT NOT NULL`, `created_at TIMESTAMPTZ NOT NULL`.
- A pack spend is a normal `credit_usage` row with `period = 'pack'`. Add a `Pack` case to `UsagePeriod`. The free, fingerprint, and Pro counters all filter on `period`, so they ignore pack rows without changes. `MarkRefunded` already works on any row.
- Pack balance is the sum of `runs` for the user minus their recorded `period = 'pack'` rows.
- In `TryRecordUsage`, when the included allowance is used up and the charge has a user ID, check the pack balance in the same transaction and insert the row with `period = 'pack'`. Return `SpendExhausted` only when both are empty. The advisory lock on the user key already serializes one user's spends.
- `GET /api/credits` gains `packRemaining`. `remaining` becomes allowance left plus `packRemaining`, so `outOfCredits` keeps working. `total` stays the allowance. The Pro reset date already comes from Clerk in `App.tsx`.
- `POST /api/packs/checkout` requires a signed-in user and uses `RateLimit.loosePolicy`. It creates a Checkout Session with `mode=payment`, one line item for `STRIPE_PACK_PRICE_ID`, and the Clerk user ID as `client_reference_id`. It returns `{ url }`. Success and cancel URLs are `{APP_ORIGIN}/app?pack=success` and `{APP_ORIGIN}/app?pack=cancelled`.
- `POST /api/packs/webhook` has no Clerk auth and no rate limit. Verify the `Stripe-Signature` header against the raw body with `STRIPE_WEBHOOK_SECRET` and return 400 if it fails. On `checkout.session.completed` with `payment_status = paid`, read the purchased line item and insert into `pack_purchases` with `ON CONFLICT (session_id) DO NOTHING`. A paid session with no user ID or no `runs` value goes to Sentry and still returns 200.
- The number of runs lives in the Stripe Price's metadata as `runs=10`, and the webhook grants what the purchased Price says. That is the Price ID mapping. An old Price keeps granting after a price change with no code change.
- The Stripe variables are optional at startup so local dev still runs. Without them the checkout route returns 503.
- The frontend hardcodes "10 runs" and "$9" in `constants.ts`. A price change needs a copy edit anyway.
- `PaywallModal` with reason `credits` and a signed-in user renders the new pack card beside `ProPlanShowcase` at `size="lg"`. For a Pro account it renders the pack card alone, so drop the early return and auto-close for that reason only.
- **Get 10 runs** saves `resumeText`, `jobDescription`, and the resume name to `sessionStorage`, calls the checkout route, and sends the browser to `url`. On load with a `pack` query param, restore the inputs and remove the param with `history.replaceState`.
- On `pack=success`, poll `getCredits` every 2 seconds for up to 20 seconds until `remaining` is above zero. If it times out, say "Payment received. Your runs will show up shortly. Refresh if they don't."
- The tailor button reads "Use a pack run" when the plan is Pro and `remaining` equals `packRemaining`.
- Landing card, FAQ, terms, and privacy copy ship in this phase, not before packs are for sale.

Not building: automated tests, a server-side analytics purchase event, the offer split for rollout step 4, a buy button outside the zero-balance dialog.

**Manual setup.** An agent can't do these.

1. In Stripe, create a one-time USD Price of $9 with metadata `runs=10`. Do it in test mode first, then live.
2. Register a webhook endpoint at `https://<api-host>/api/packs/webhook` for `checkout.session.completed`.
3. Set `STRIPE_SECRET_KEY`, `STRIPE_PACK_PRICE_ID`, `STRIPE_WEBHOOK_SECRET`, and `APP_ORIGIN` on the backend.
4. Read and approve the new terms and privacy wording before it ships.

## Rollout and checks

There are no automated tests in this repo and this work doesn't add any. Every check below is a manual pass.

1. Record the current funnel, then switch the existing Pro offer from annual-first to monthly-first. Count users who export a first result, come back for another application, see a paid offer, start checkout, and pay. Use provider-confirmed payments for sales counts.
2. Apply the two-run trial to every account, existing ones included. Anyone who already used two or more runs lands at zero, and `GetStatus` already floors the balance there. Test signup before the first run, signup after the guest run, and the third-run paywall. In each case verify that the previous result can still be exported.
3. Test a real Stripe test-mode checkout before selling packs. Cover cancellation, payment without returning to the app, duplicate delivery, repeat purchase, a failed tailor, and two requests for the last credit. Verify that only the purchasing account receives the runs and that Pro access doesn't change.
4. Compare the pack-plus-Pro offer with Pro alone at the **same two-run limit**. Count unique buyers and net revenue per user shown the offer, split by pack and Pro. Also track revenue per new signup and the share who return to tailor again: an earlier paywall can boost conversion among viewers while driving more people away. If few people ever attempt run three, investigate the first result before adding more pack sizes.

## Open questions

1. Step 4 has no stopping rule. Before launch, pick how many paywall views to wait for and what result removes the pack. At low traffic a split test may never settle. A before and after comparison over a fixed window is the honest fallback.

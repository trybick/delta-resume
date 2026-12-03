# Pro Checkout

Upgrading from a free account to Pro. Pro is a Clerk-managed subscription ($9/month or similar). The paywall modal shows a Pro plan showcase, and clicking "Upgrade" opens Clerk's subscription UI (either embedded or a redirect to Clerk's hosted checkout).

After subscribing, the user becomes a **Pro** account. Pro features unlock: unlimited tailors, cover letter tone/length settings, missing requirements, draft bullets, and up to 10 saved resumes.

## Sub-features

- **Pro plan showcase**: Modal or section showing Pro benefits (unlimited tailors, cover letter settings, etc.)
- **Clerk subscription UI**: Embedded component or redirect to Clerk's checkout page
- **Subscription confirmation**: After subscribing, Clerk sends a webhook to the backend, which records the subscription in Clerk's metadata or checks `subscription.status === 'active'`
- **Credits become unlimited** (or a high monthly limit, e.g. 500)
- **Pro features unlock**: Cover letter settings panel, missing requirements, draft bullets, 10 saved resumes

## How to get to it (user POV)

1. Sign in as a free user (not Pro)
2. Click "Upgrade to Pro" in the app header or footer
3. OR: Try to access a Pro feature (cover letter settings, missing requirements) → paywall opens with Pro showcase
4. Click "Upgrade" or "Subscribe to Pro" button
5. Clerk's subscription UI opens (embedded modal or redirect)
6. Enter payment info (test card in Clerk test mode: `4242 4242 4242 4242`, any future expiry, any CVC)
7. Submit payment
8. Clerk processes the subscription (test mode: instant approval)
9. App refreshes credits, closes the paywall, unlocks Pro features

## Driving it with Playwright

### With Clerk test mode subscription (recommended)

Clerk test mode includes a test subscription feature. You can create a test subscription without real charges.

```typescript
// ... after signing in as a free user

// Open Pro paywall
await page.click('role=button[name=/upgrade to pro/i]'); // In header or footer
await page.waitForSelector('role=dialog', { timeout: 5000 });

// Verify Pro showcase content
const proShowcase = page.locator('text=/pro plan|unlimited tailors/i');
await expect(proShowcase).toBeVisible();

await page.screenshot({ path: '/opt/cursor/artifacts/paywall-pro-upgrade.png', fullPage: true });

// Click Upgrade button
const upgradeButton = page.locator('role=button[name=/upgrade|subscribe/i]');
await upgradeButton.click();

// Clerk's subscription UI opens
// This may be an embedded Stripe Checkout component, or a redirect to Clerk's hosted checkout
// For test mode, Clerk may show a mock checkout or use Stripe test mode

// If embedded (Stripe Checkout iframe):
const checkoutFrame = page.frameLocator('iframe[name*="stripe"]');
await checkoutFrame.locator('role=textbox[name=/card number/i]').fill('4242424242424242');
await checkoutFrame.locator('role=textbox[name=/expiry/i]').fill('12/34');
await checkoutFrame.locator('role=textbox[name=/cvc/i]').fill('123');
await checkoutFrame.locator('role=button[name=/pay|subscribe/i]').click();

// If redirect (Clerk hosted):
// await page.waitForURL('**/clerk.accounts.dev/**', { timeout: 5000 });
// (Fill out the hosted checkout form, then wait for redirect back)

// Wait for redirect back to app
await page.waitForURL('**/app', { timeout: 10000 });

// Verify Pro status
// Credits badge should show "Pro" or "Unlimited" or similar
const creditsLabel = page.locator('text=/pro|unlimited/i');
await expect(creditsLabel).toBeVisible({ timeout: 5000 });

await page.screenshot({ path: '/opt/cursor/artifacts/after-pro-upgrade.png', fullPage: true });

// Verify Pro features are unlocked
// E.g. cover letter settings panel is visible
await page.click('role=tab[name=/cover letter/i]');
const toneDropdown = page.locator('role=combobox[name=/tone/i]');
await expect(toneDropdown).toBeVisible(); // Was locked/hidden before upgrade

await page.screenshot({ path: '/opt/cursor/artifacts/pro-cover-letter-settings.png', fullPage: true });
```

### Key Selectors

- **Upgrade button** (in paywall): `role=button[name=/upgrade|subscribe|get pro/i]`
- **Stripe Checkout iframe**: `iframe[name*="stripe"]` or `iframe[src*="checkout.stripe.com"]`
- **Card number field**: `role=textbox[name=/card number/i]` (inside iframe)
- **Expiry field**: `role=textbox[name=/expiry|expiration/i]` (inside iframe)
- **CVC field**: `role=textbox[name=/cvc|cvv/i]` (inside iframe)
- **Pay button**: `role=button[name=/pay|subscribe/i]` (inside iframe)
- **Pro badge** (post-upgrade): Text matching "Pro", "Unlimited", or badge in header

## Gotchas

- **Clerk subscription integration**: Clerk manages subscriptions via Stripe (or other providers). For testing, use Clerk's test mode + Stripe test mode. No real charges are made.
- **Test credit card**: In Stripe test mode, use `4242 4242 4242 4242` (any future expiry, any CVC). This card always succeeds.
- **Webhook delay**: After subscribing, Clerk sends a webhook to the backend (`POST /api/webhooks/clerk` or similar). The backend updates the user's subscription status. This is usually instant in test mode, but allow a few seconds for the backend to process.
- **Credits refresh**: After upgrading to Pro, the app calls `GET /api/credits` → returns `{ "plan": "pro", "remaining": 500, "total": 500 }` (or unlimited). The header badge updates to "Pro" or "Unlimited".
- **Pro features unlock**: Cover letter settings, missing requirements, draft bullets, and 10 saved resumes are now accessible. Verify the UI shows these features (e.g. settings dropdowns are no longer locked).
- **Clerk keys + subscription plan required**: To test Pro checkout, you need:
  1. Clerk test keys (`pk_test_...`, `sk_test_...`)
  2. A Clerk subscription plan configured (e.g. "Pro" at $9/month)
  3. Stripe test mode enabled in Clerk
- **Iframe challenges**: Stripe Checkout renders in an iframe. Use Playwright's `page.frameLocator()` to interact with fields inside the iframe.
- **Redirect flow**: Some Clerk setups redirect to a hosted checkout page (not embedded). For testing, configure the redirect URL to `http://localhost:5200` and handle the redirect back after payment.

## Verification

After Pro upgrade:

1. **Check database**: The backend doesn't store subscription status directly (Clerk owns it). The backend queries Clerk's API or webhook data to check if `user.subscription.status === 'active'` and `user.subscription.plan.slug === 'pro'`.

2. **Credits API**: Call `GET /api/credits` → returns `{ "plan": "pro", "remaining": 500, "total": 500, ... }` (or unlimited).

3. **Clerk subscription**: In Clerk Dashboard (test mode), verify the user has an active subscription.

4. **Pro features unlocked**:
   - Cover letter settings panel visible
   - Missing requirements section visible (if implemented)
   - Saved resumes limit is 10 (was 1 for free)
   - No more "Upgrade to Pro" prompts

5. **Analytics** (if GA4 is enabled):
   - Event `upgrade_click` (when user clicks Upgrade button)
   - Event `subscription_complete` (after Clerk webhook confirms subscription)

6. **Screenshots**: `paywall-pro-upgrade.png`, `after-pro-upgrade.png`, `pro-cover-letter-settings.png`.

7. **Backend webhook logs**: Confirm Clerk webhook received and processed (logs show `Received Clerk webhook: user.subscription.created` or similar).

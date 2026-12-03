# Sign-Up

Creating a free account from the paywall. Guests are prompted to sign up after exhausting credits or when trying to export. The paywall embeds Clerk's SignUp component, which offers email/password or social sign-in (Google, GitHub, etc.).

After signing up, the user becomes a **free** account (not Pro yet). They land back in the app, with the pending tailor run (if any) restored, and are shown the Pro plan step (upsell) or the tool page.

## Sub-features

- **Clerk SignUp component**: Email/password or social (Google, GitHub)
- **Free account creation**: User becomes authenticated, gets 3–4 total tailor credits
- **Pending run restoration**: If the user was mid-tailor, the results are restored after sign-up (via `claimTailorRun` API)
- **Pro plan step** (optional upsell): After sign-up, the app may show a Pro plan offer (modal or inline banner)
- **Credits refresh**: After sign-up, credits increase from guest 1 → free 4 (or similar)

## How to get to it (user POV)

1. As a guest, complete a tailor run → exhausts the 1 free credit (unless `BACKEND_RUNNING_LOCALLY=true`)
2. Click "Tailor Resume" again → button says "Get more credits"
3. Click the button → paywall opens with "Create a free account for 3 more credits"
4. Click "Sign up" or social button (e.g. "Sign in with Google")
5. Complete Clerk's sign-up flow (verify email, set password, or OAuth redirect)
6. Land back in the app as a signed-in free user
7. See the pending tailor run restored (if any)
8. (Optional) See a Pro plan upsell modal or banner

## Driving it with Playwright

### Without real Clerk keys (mock/stub)

If Clerk keys are missing, the SignUp component won't render. You can still test the **paywall open** behavior and verify the UI prompts sign-up, but cannot complete the flow.

### With Clerk test keys (recommended)

Use Clerk's test mode:
- `pk_test_...` publishable key
- `sk_test_...` secret key
- Clerk Dashboard → test mode enabled

**Important:** Use **test mode** accounts only. Do not use production Clerk keys for verification runs.

```typescript
// ... after guest exhausts credits and clicks "Get more credits"

// Paywall opens
await page.waitForSelector('role=dialog', { timeout: 5000 });

// Clerk SignUp component renders
const signUpForm = page.locator('.cl-rootBox');
await expect(signUpForm).toBeVisible();

// Screenshot paywall
await page.screenshot({ path: '/opt/cursor/artifacts/paywall-before-signup.png', fullPage: true });

// Option 1: Social sign-in (Google)
// Note: OAuth redirect requires Clerk test mode redirect URL to localhost:5200
const googleButton = page.locator('role=button[name=/sign in with google/i]');
if (await googleButton.count() > 0) {
  await googleButton.click();
  
  // Clerk redirects to Google OAuth (or test mode mock)
  // For test mode, Clerk may auto-approve without leaving the page
  // Wait for redirect back
  await page.waitForURL('**/app', { timeout: 10000 });
}

// Option 2: Email/password
// (This is more involved: type email, type password, click Continue, verify email link, etc.)
// For fast testing, use social sign-in in test mode.

// After sign-up, user is back in the app
// Verify signed-in state (e.g. user menu shows email)
const userMenu = page.locator('role=button[name=/account|user/i]');
await expect(userMenu).toBeVisible({ timeout: 5000 });

// Screenshot post-sign-up
await page.screenshot({ path: '/opt/cursor/artifacts/after-signup.png', fullPage: true });

// Check credits badge (should show free account credits)
const creditsLabel = page.locator('text=/\d+ remaining|credits/i');
await expect(creditsLabel).toBeVisible();
```

### Key Selectors

- **Clerk SignUp form**: `.cl-rootBox` or `.cl-component-sign-up`
- **Social buttons**: `role=button[name=/sign in with google|github/i]`
- **Email field**: `role=textbox[name=/email/i]`
- **Password field**: `role=textbox[name=/password/i]` (type="password")
- **Continue button**: `role=button[name=/continue/i]`
- **User menu** (post-sign-in): `role=button[name=/account|user/i]` or avatar icon in header

## Gotchas

- **Clerk test mode redirect**: For social sign-in (Google, GitHub), Clerk redirects to the OAuth provider. In test mode, you can configure a test domain (e.g. `localhost:5200`) and Clerk auto-approves without a real OAuth flow. This makes testing much faster.
- **Email verification**: For email/password sign-up, Clerk sends a verification email. In test mode, you can use a "magic link" or disable email verification for faster testing.
- **Pending run restoration**: After sign-up, if the user had a pending tailor run (saved in `sessionStorage` or similar), the app calls `POST /api/tailor-runs/claim` to associate the run with the new user. This is automatic; just verify the results are still visible after sign-up.
- **Pro upsell**: After sign-up, the app may show a Pro plan offer (modal or banner). For testing, verify it appears (if implemented), but you don't need to click through to subscription unless testing Pro checkout.
- **Credits refresh**: After sign-up, the backend recalculates credits. Free accounts get 3–4 total. With `BACKEND_RUNNING_LOCALLY=true`, guests and free accounts both get unlimited credits (rate limits disabled).
- **Clerk keys required**: Without Clerk keys, the SignUp component won't render. You'll see an error or blank modal. Use test keys for verification.

## Verification

After sign-up:

1. **Check database**: User row in Clerk (or Clerk test mode dashboard), and no new row in Delta Resume's DB (Delta Resume doesn't store users; it uses Clerk's `userId` and `email` for `saved_resumes` and `tailor_runs`).

2. **Credits API**: Call `GET /api/credits` → returns `{ "remaining": 3, "total": 4, "isAuthenticated": true, "plan": "free" }` (or similar).

3. **Pending run restored**: If the user had a pending tailor run, the results panel shows it after sign-up.

4. **Analytics** (if GA4 is enabled):
   - Event `paywall_signup_action` (when user clicks social button or submits email)
   - Event `signup_complete` (after Clerk redirects back)

5. **Screenshots**: `paywall-before-signup.png`, `after-signup.png`.

6. **User menu**: Verify the app header shows the user's email or avatar (Clerk's `<UserButton />` component).

# Paywall

The paywall modal opens in several scenarios to prompt guests to sign up or existing users to upgrade to Pro. It shows Clerk's SignUp component (for guests) or a Pro plan showcase (for free users).

## Sub-features

- **SignUp reason**: Guest has no account; show Clerk SignUp form
- **Credits reason**: User is out of credits; prompt to upgrade (or sign up if guest)
- **Export reason**: Guest tries to export (copy is allowed, but DOCX/PDF export is gated); show sign-up prompt
- **Upgrade reason**: Free user tries a Pro feature (cover letter settings, missing requirements, draft bullets); show Pro plan showcase
- **SavedLimit reason**: Free user tries to save more than 1 resume (Pro limit is 10); prompt to upgrade
- **CoverLetter reason**: Free user tries to change cover letter settings (Pro feature)
- **Gaps reason**: Free user tries to view missing requirements (Pro feature)

## How to get to it (user POV)

**For guests:**

1. Complete a tailor run (uses 1 credit)
2. Try to tailor again after credits are exhausted → "Get more credits" button opens paywall (SignUp)
3. OR: Try to export (DOCX/PDF) → "Create a free account to export" link opens paywall (SignUp)

**For free users (signed in, not Pro):**

1. Click "Upgrade to Pro" in header or footer
2. OR: Try to change cover letter tone/length → paywall (Upgrade)
3. OR: Try to view missing requirements → paywall (Upgrade)
4. OR: Try to save a 2nd resume → paywall (SavedLimit)

## Driving it with Playwright

### Open paywall (guest sign-up after export attempt)

```typescript
// ... after a successful tailor run

// Try to export as guest
await page.click('role=button[name=/download|export/i]');
await page.click('role=menuitem[name=/DOCX/i]'); // Or look for "Create a free account to export" menu item

// Paywall modal opens
await page.waitForSelector('role=dialog', { timeout: 5000 });

// Verify SignUp component is rendered
const signUpForm = page.locator('.cl-rootBox'); // Clerk's SignUp root
await expect(signUpForm).toBeVisible();

await page.screenshot({ path: '/opt/cursor/artifacts/paywall-signup.png', fullPage: true });

// Close modal
await page.click('role=button[name=/close/i]');
```

### Open paywall (free user tries Pro feature)

```typescript
// ... after signing in as a free user and completing a tailor run

// Switch to Cover Letter tab
await page.click('role=tab[name=/cover letter/i]');

// Try to open settings (Pro feature)
// If settings panel shows a lock icon or "Upgrade to Pro" link
const upgradeLink = page.locator('text=/upgrade to pro/i');
await upgradeLink.click();

// Paywall modal opens with Pro plan showcase
await page.waitForSelector('role=dialog', { timeout: 5000 });

const proShowcase = page.locator('text=/pro plan|unlimited tailors/i');
await expect(proShowcase).toBeVisible();

await page.screenshot({ path: '/opt/cursor/artifacts/paywall-upgrade.png', fullPage: true });
```

### Key Selectors

- **Paywall modal**: `role=dialog` or `.mantine-Modal-root`
- **Close button**: `role=button[name=/close/i]` (X icon in top-right)
- **Clerk SignUp form**: `.cl-rootBox` or `form` with Clerk's social buttons / email field
- **Pro showcase**: Text matching "Pro plan", "Unlimited tailors", "$9/month" or similar
- **Sign Up button** (Clerk): `role=button[name=/continue|sign up|sign in with/i]`
- **Upgrade button** (Pro): `role=button[name=/upgrade|subscribe/i]` or link to Clerk subscription

## Gotchas

- **Clerk test mode required**: To drive the SignUp flow, you need Clerk test keys (`pk_test_...`, `sk_test_...`). Without them, the SignUp component won't render (or will error).
- **Pro subscription flow**: Clicking "Upgrade" in the paywall opens Clerk's subscription UI (hosted or component). For testing, use Clerk's test mode subscription feature (no real charges).
- **Paywall auto-closes**: If a guest signs up and the modal reason was "signUp" or "export", the modal auto-closes after sign-in. If the reason was "upgrade" and the user is now Pro, the modal also auto-closes.
- **Multiple reasons**: The paywall can open for different reasons. The UI changes based on the reason (SignUp form vs. Pro showcase). Track which reason triggered it by checking the modal's title or content.
- **Export gating**: Guests can **copy** the tailored resume to clipboard, but cannot export DOCX/PDF. The export menu shows "Create a free account to export" (triggers paywall). Signed-in users (free or Pro) can export.

## Verification

After the paywall opens:

1. **Screenshot**: Capture the modal state (`paywall-signup.png`, `paywall-upgrade.png`, etc.).

2. **Analytics** (if GA4 is enabled):
   - Event `paywall_open` with reason (signUp, credits, export, upgrade, etc.)
   - If user signs up: Event `paywall_signup_action`
   - If user upgrades: Event `upgrade_click`

3. **Close behavior**: Verify modal closes on clicking the X button or backdrop (Mantine Modal default).

4. **Post-sign-up state**: If the user signs up from the paywall, the app should:
   - Refresh credits (guests → free users get 3–4 total credits)
   - Persist the pending tailor run (if one was in progress before sign-up)
   - Redirect back to the tool or results

5. **Post-upgrade state**: If the user upgrades to Pro:
   - Credits become unlimited (or a high monthly limit)
   - Pro features (cover letter settings, missing requirements, draft bullets) become accessible
   - Paywall no longer opens for Pro features

# Delta Resume Features

This directory documents the user-facing features of Delta Resume and how to drive them with Playwright for verification.

Each feature file covers:
- **Sub-features**: What the feature includes
- **How to get to it (user POV)**: The user journey
- **Driving it with Playwright**: Selectors, waits, and actions
- **Gotchas**: Edge cases, timing issues, and what needs real keys

## Feature Files

1. [**guest-tailor-run.md**](guest-tailor-run.md) — Paste resume + job, review inline diffs, accept/reject changes (no account)
2. [**cover-letter.md**](cover-letter.md) — Cover letter generation on the second tab, with Pro tone/length settings
3. [**paywall.md**](paywall.md) — When it opens (credits, signUp, export, upgrade), what it shows
4. [**sign-up.md**](sign-up.md) — Creating a free account from the paywall, landing on Pro plan step
5. [**pro-checkout.md**](pro-checkout.md) — Pro subscription checkout flow
6. [**export.md**](export.md) — Copy, DOCX, and PDF export (gated for guests, requires sign-up)

## Common Requirements

- **Anthropic API key** (`ANTHROPIC_API_KEY`): Required for all tailor runs and cover letters.
- **Clerk test keys**: Required for sign-up, Pro checkout, and any authenticated feature. Use Clerk **test mode** (`pk_test_...`, `sk_test_...`) or a dedicated dev instance.
- **IP_HASH_SALT**: Required by the backend; generate with `openssl rand -hex 32`.
- **BACKEND_RUNNING_LOCALLY=true**: Disables rate limits and gives unlimited guest credits (for local testing).

## Testing Strategy

For **guest flows** (tailor run, cover letter view, paywall triggers): Clerk keys are optional. The app works without them.

For **authenticated flows** (sign-up, saved resumes, Pro checkout, export): Clerk keys are required. Use test mode or a dev Clerk instance. **Do not** use production Clerk keys for verification runs.

For **Pro features** (cover letter settings, missing requirements, draft bullets): The backend checks `user.public_metadata.lifetimePro: true` or a valid Pro subscription. For testing:
- Use Clerk's test mode and manually set `publicMetadata.lifetimePro = true` on a test user, OR
- Use a Clerk dev instance with subscriptions enabled.

For **exports** (DOCX/PDF): Signed-in users can export. Guests see the paywall. For PDF export, LibreOffice (`soffice`) is used on the backend for high-quality conversion. If unavailable, the frontend falls back to a client-side image-based PDF (lower quality).

## Real Keys vs Mocks

**Real external boundaries:**
- **Anthropic API**: Use a real key with a low-spend limit, or mock at the HTTP boundary (intercept `https://api.anthropic.com`).
- **Clerk**: Use test mode (recommended) or a dev instance. Test mode gives you full control over users, metadata, and subscriptions without hitting Clerk's production.
- **Google Analytics**: Optional. If `VITE_GA_MEASUREMENT_ID` is set, GA4 events are fired. Verify in the Network tab or GA4 DebugView. For local tests, leaving it unset is fine.

**What to avoid:**
- Using production Clerk keys in verification runs.
- Creating real subscriptions or charges during tests (use Clerk's test mode subscription simulation).
- Skipping the real UI flow by calling backend endpoints directly.

# Guest Tailor Run

The core feature: a guest (no account) pastes a resume and job description, clicks "Tailor Resume", and reviews AI-suggested inline diffs. Each bullet shows word-level changes (green = added, red strikethrough = removed). The user can accept or revert each change individually.

## Sub-features

- Paste or upload resume text (plain text or DOCX)
- Paste job description
- Click "Tailor Resume" button
- Wait for tailoring (shows "Tailoring…" loader, up to 60s)
- Review results panel:
  - Coverage badge (e.g. "7/10 requirements covered")
  - Inline diff bullets (each change is accept/revert toggle)
  - Context lines (unchanged resume lines shown collapsed)
- Accept/revert individual changes (click revert icon per bullet)
- Copy tailored bullet to clipboard
- See "Free credits remaining" badge (guests get 1 free tailor, or 4 if `BACKEND_RUNNING_LOCALLY=true`)

## How to get to it (user POV)

1. Land on homepage (`/`)
2. Click "Try free" or "Get started" → navigates to `/app`
3. Paste resume text into the first textarea
4. Paste job description into the second textarea
5. Click "Tailor Resume" (enabled once both fields have text)
6. Wait while the backend calls Anthropic API (10–60s)
7. See results panel with diff bullets and coverage

## Driving it with Playwright

```typescript
import { chromium } from 'playwright';

const browser = await chromium.launch({ headless: false });
const context = await browser.newContext({ viewport: { width: 1280, height: 900 } });
const page = await context.newPage();

// Navigate to app
await page.goto('http://localhost:5200');
await page.waitForLoadState('networkidle');

// Go to tool page
await page.click('role=button[name=/try free/i]');
await page.waitForURL('**/app');

// Fill resume
const resumeBox = page.locator('textarea').first();
await resumeBox.fill(`Jane Doe
Software Engineer

• Built REST APIs
• Led team of 5`);

// Fill job description
const jobBox = page.locator('textarea').nth(1);
await jobBox.fill('Senior Backend Engineer needed. API design, distributed systems, leadership.');

// Screenshot before tailor
await page.screenshot({ path: '/opt/cursor/artifacts/guest-before-tailor.png', fullPage: true });

// Click Tailor
await page.click('.tailor-button');

// Wait for results (spinner shows "Tailoring…")
await page.waitForSelector('text=/coverage|requirements covered/i', { timeout: 60000 });

// Screenshot results
await page.screenshot({ path: '/opt/cursor/artifacts/guest-after-tailor.png', fullPage: true });

// Find first revert button (IconRefresh or similar)
const firstRevert = page.locator('role=button').filter({ hasText: /revert/i }).first();
await firstRevert.click(); // Reverts the first change
await page.waitForTimeout(500);

// Screenshot after revert
await page.screenshot({ path: '/opt/cursor/artifacts/guest-after-revert.png', fullPage: true });

// Re-accept (click again)
await firstRevert.click();

// Copy a bullet
const firstCopy = page.locator('role=button').filter({ hasText: /copy/i }).first();
await firstCopy.click();
await page.waitForTimeout(500); // Check for "Copied!" tooltip or similar

await context.close();
await browser.close();
```

### Key Selectors

- **Resume textarea**: `page.locator('textarea').first()` or `role=textbox` with label matching "resume"
- **Job description textarea**: `page.locator('textarea').nth(1)` or `role=textbox` with label matching "job"
- **Tailor button**: `.tailor-button` or `role=button[name="Tailor Resume"]`
- **Tailoring loader**: Text "Tailoring…" or `role=status`
- **Coverage badge**: Text matching `/\d+ requirements covered/i` or `role=status`
- **Diff bullet container**: Each change is in a Paper/Card; look for the diff text with green/red highlights
- **Revert button**: `role=button` with Tooltip "Revert to original" or icon (IconRefresh, IconArrowBackUp)
- **Copy button**: `role=button` with Tooltip "Copy bullet" or IconCopy

## Gotchas

- **Wait for Anthropic response**: The tailor run makes an API call to Anthropic (10–60s). Use a generous timeout (60s) for `waitForSelector`.
- **Credits decrement**: After a successful tailor, the backend records one credit usage in `credit_usage` table. For guests, this is tracked by IP hash + fingerprint. With `BACKEND_RUNNING_LOCALLY=true`, guests get unlimited credits.
- **Network errors**: If `ANTHROPIC_API_KEY` is missing or invalid, the backend returns 500. The frontend shows an error alert. Verify the key is set before running.
- **Empty results**: If resume or job description is too short or malformed, Anthropic may return no changes. The UI shows "No changes suggested" or similar.
- **Revert state**: Each bullet has a `decision` state: `accepted` (green border) or `reverted` (gray border, shows original text). Clicking the revert button toggles this. The state is local until the user exports or is signed in (then it's saved to `tailor_runs.decisions`).
- **Copy to clipboard**: The copy button uses `navigator.clipboard.writeText()`. In headless mode or without HTTPS, this may fail. Run headed or use a local HTTPS proxy for full testing.

## Verification

After the run:

1. **Check database**: One row in `credit_usage` with `feature='tailor'`, `status='recorded'`, `plan='guest'`.

```bash
psql -d deltaresume -c "SELECT id, feature, status, plan, used_at FROM credit_usage ORDER BY used_at DESC LIMIT 1;"
```

2. **Backend logs**: Confirm Anthropic API call logged (token counts, latency).

3. **Screenshots**: `before-tailor.png`, `after-tailor.png`, `after-revert.png` exist in `/opt/cursor/artifacts/`.

4. **Analytics** (if GA4 is enabled): Event `tailor_resume` fired.

5. **Credits response**: Call `GET /api/credits` → returns `{ "remaining": 0, "total": 1, ... }` for a guest after one run (unless `BACKEND_RUNNING_LOCALLY=true`, then remaining stays high).

---
name: verify-delta-resume
description: Drive the Delta Resume web UI (paste job, review AI-tailored resume diffs, cover letters) like a real user. Prove changes work with screenshots, videos, and DB/analytics verification.
---

# Delta Resume Verification

This skill lets you drive the Delta Resume web app (Vite + React + Mantine frontend, F# + Giraffe backend) through its real UI, as a user would, and capture proof that a change works.

**When to use this:** After implementing a user-facing change, to demonstrate it works by driving the actual web UI through Playwright, verifying side effects (database rows, analytics events), and capturing evidence (screenshots, screen recordings).

## Launch

Start the backend and frontend dev servers, create the database if needed, and wait for both to be healthy.

### Prerequisites

- **PostgreSQL** must be installed and running
- **Node.js** and **npm** for the frontend
- **.NET SDK** for the backend
- **Anthropic API key** (required for tailor runs; set `ANTHROPIC_API_KEY`)
- **Clerk test keys** (optional for guest flows; required for sign-up and Pro features)
- **IP_HASH_SALT** (required; generate with `openssl rand -hex 32`)

### Database Setup

```bash
# Create database if it doesn't exist
psql -lqt | cut -d \| -f 1 | grep -qw deltaresume || createdb deltaresume

# Schema auto-creates on backend startup
```

### Environment Variables

**Backend** (`backend/DeltaResume.Api/.env`):

```bash
ANTHROPIC_API_KEY=sk-ant-...  # Required for tailor runs
CLERK_FRONTEND_API_URL=https://your-instance.clerk.accounts.dev  # Optional for guests
CLERK_SECRET_KEY=sk_test_...  # Optional for guests; required for sign-up/Pro tests
IP_HASH_SALT=$(openssl rand -hex 32)  # Required
BACKEND_RUNNING_LOCALLY=true  # Enables unlimited guest credits, disables rate limits
DATABASE_URL=Host=localhost;Database=deltaresume  # Optional; this is the default
```

**Frontend** (`frontend/.env` or `frontend/.env.development.local`):

```bash
VITE_CLERK_PUBLISHABLE_KEY=pk_test_...  # Required for Clerk UI; optional for guest-only tests
# VITE_API_BASE_URL is unset for local dev (Vite proxies /api to localhost:5100)
# VITE_GA_MEASUREMENT_ID is optional; tracks analytics events when set
```

### Start Commands

The backend runs with `dotnet watch run` (hot-reloads on changes). The frontend runs with `npm run dev`.

```bash
# Backend (from repo root)
cd backend/DeltaResume.Api && dotnet watch run &
BACKEND_PID=$!

# Frontend (from repo root)
cd frontend && npm run dev &
FRONTEND_PID=$!
```

**Note:** Per the project rules, these servers usually run **outside Cursor** (iTerm, Terminal.app). Check health before starting.

### Wait for Ready

Backend: `http://localhost:5100/api/health` returns `{"status":"healthy"}`

Frontend: `http://localhost:5200` returns HTTP 200

```bash
# Wait for backend
until curl -sf http://localhost:5100/api/health | grep -q '"status":"healthy"'; do
  echo "Waiting for backend..."
  sleep 1
done

# Wait for frontend
until curl -sf -o /dev/null -w "%{http_code}" http://localhost:5200 | grep -q '^200$'; do
  echo "Waiting for frontend..."
  sleep 1
done

echo "✓ Backend and frontend are ready"
```

### Teardown

After verification completes, stop the servers (only if **you** started them in this skill run).

```bash
# If you started them above
kill $BACKEND_PID $FRONTEND_PID 2>/dev/null
```

**Do not** stop servers the user is running externally.

## Doctor

Read-only health check. Runs before driving the UI to confirm the environment is usable.

```bash
# 1. Check backend health
curl -sf http://localhost:5100/api/health

# Expected: {"status":"healthy"}

# 2. Check frontend is serving
curl -sf -o /dev/null -w "%{http_code}" http://localhost:5200

# Expected: 200

# 3. Verify database exists and backend can connect
psql -d deltaresume -c "\dt" 2>/dev/null

# Expected: List of tables (credit_usage, saved_resumes, user_settings, tailor_runs)
# If tables are missing, backend auto-creates them on first request

# 4. Check Anthropic key is set (required for tailor runs)
[ -n "$ANTHROPIC_API_KEY" ] && echo "✓ ANTHROPIC_API_KEY is set" || echo "✗ ANTHROPIC_API_KEY missing"

# 5. Check Clerk keys (optional for guests, required for sign-up/Pro)
[ -n "$CLERK_FRONTEND_API_URL" ] && echo "✓ Clerk configured" || echo "○ Clerk not configured (guest-only mode)"
```

If any check fails, report it and fix before proceeding.

## Drive

Selectors for Playwright (or browser/CDP). Prefer ARIA roles and accessible names; fall back to data attributes or stable class names.

### Playwright Setup

Install Playwright browsers on first use:

```bash
cd /agent/repos/delta-resume
npx playwright install chromium
```

### Key Selectors

The app uses Mantine components. Most interactive elements are buttons, textareas, or Mantine controls. Use `role` and accessible labels where possible.

**Landing page:**
- Try Free button (header): `role=button[name="Try free"]`
- Example link: `role=button[name=/example/i]` or similar
- Get Started (hero CTA): `role=button[name=/get started/i]` or `role=link[name=/get started/i]`

**Tool page (`/app`):**
- Resume paste area: `role=textbox[name=/resume/i]` or `.tailor-form textarea` (Mantine Textarea)
- Job description paste area: `role=textbox[name=/job description/i]` or `textarea` with placeholder
- Tailor Resume button: `.tailor-button` or `role=button[name="Tailor Resume"]`
- Tailoring loader: Look for text "Tailoring…" or `role=status`

**Results panel:**
- Resume tab: `role=tab[name="Resume"]`
- Cover Letter tab: `role=tab[name="Cover Letter"]`
- Diff bullets: `role=article` or `.diff-bullet` containers
- Accept/Revert toggle: `role=button[name=/revert|restore/i]` per bullet (IconRefresh or IconArrowBackUp)
- Copy bullet: `role=button[name=/copy/i]`
- Export menu trigger: `role=button[name=/download|export/i]`
- Export menu items: `role=menuitem[name=/DOCX|PDF/i]`

**Paywall modal:**
- Modal: `role=dialog` or `.mantine-Modal-root`
- Sign Up form (Clerk): `.cl-rootBox` or Clerk's SignUp component renders form fields
- Upgrade to Pro CTA: `role=button[name=/upgrade|subscribe/i]`

**Applications list (`/applications`):**
- Runs list: `role=list` or Card grid
- Reopen button: `role=button[name=/open|view/i]`

### Sample Playwright Script

```typescript
import { chromium } from 'playwright';

const browser = await chromium.launch({ headless: false });
const context = await browser.newContext({
  viewport: { width: 1280, height: 800 },
  recordVideo: { dir: '/tmp/playwright-videos', size: { width: 1280, height: 800 } }
});
const page = await context.newPage();

// Navigate to the app
await page.goto('http://localhost:5200');

// Wait for app to load
await page.waitForLoadState('networkidle');

// Click "Get Started" or navigate to /app
await page.click('role=button[name=/try free|get started/i]');
await page.waitForURL('**/app');

// Paste resume text
const resumeBox = page.locator('role=textbox').first(); // or more specific selector
await resumeBox.fill('Jane Doe\nSoftware Engineer\n\n• Built scalable APIs\n• Led team of 5');

// Paste job description
const jobBox = page.locator('textarea').nth(1); // Adjust selector as needed
await jobBox.fill('Looking for a Senior Backend Engineer with API design experience...');

// Click Tailor
await page.click('.tailor-button');

// Wait for results
await page.waitForSelector('text=/tailored|coverage/i', { timeout: 60000 });

// Accept a diff (click revert button to toggle)
const firstDiffRevert = page.locator('role=button[name=/revert/i]').first();
await firstDiffRevert.click(); // Reverts the first change

// Switch to Cover Letter tab
await page.click('role=tab[name="Cover Letter"]');

// Screenshot
await page.screenshot({ path: '/opt/cursor/artifacts/cover-letter-tab.png', fullPage: true });

await context.close();
await browser.close();
```

### Common Pitfalls

- **Mantine dropdowns/menus:** Use `role=menuitem` after clicking the trigger.
- **Clerk SignUp form:** Renders inside `.cl-rootBox` or similar. Wait for `role=button[name=/continue|sign up/i]`.
- **Tabs:** Mantine Tabs use `role=tab`. Click the tab, then verify the panel content appears.
- **Export gating:** Guests see "Create a free account to export" (triggers paywall). Signed-in users can export directly.

## Evidence

Prove the change works by capturing:

1. **Screenshots** of key states (before action, after action, diff view, cover letter, paywall, etc.)
2. **Screen recording** of the full user journey (Playwright `recordVideo` or RecordScreen tool for browser+desktop)
3. **Database verification** (query `tailor_runs`, `credit_usage`, `saved_resumes` tables to confirm side effects)
4. **Analytics events** (if `VITE_GA_MEASUREMENT_ID` is set, verify GA4 events are fired; check Network tab or backend logs)
5. **API request logs** (backend logs show requests, token counts, Anthropic calls)

**Standards:**
- Drive the **real user path**, not test-only endpoints.
- Verify **side effects**: DB rows created, credit usage recorded, analytics events fired.
- Use **mocks only at real external boundaries** (Anthropic API can be real if key is set, or mocked; Clerk can be test mode).
- **No shortcuts**: If a feature requires sign-up, drive the sign-up flow (or use Clerk test mode).

**Where to save evidence:**
- Screenshots: `/opt/cursor/artifacts/<descriptive-name>.png`
- Videos: `/opt/cursor/artifacts/<descriptive-name>.webm` (Playwright) or `.mp4` (RecordScreen)
- Logs: Capture relevant backend logs to `/opt/cursor/artifacts/backend-logs.txt`

**Example verification after a guest tailor run:**

```bash
# 1. Check database for the run
psql -d deltaresume -c "SELECT id, feature, status, used_at FROM credit_usage ORDER BY used_at DESC LIMIT 1;"

# Expected: One row with feature='tailor', status='recorded'

# 2. Verify guest credits were decremented (backend logs or /api/credits response)

# 3. Confirm Anthropic API was called (backend logs show token counts)

# 4. Screenshots exist
ls -lh /opt/cursor/artifacts/*.png

# 5. Video exists
ls -lh /opt/cursor/artifacts/*.webm
```

## Cleanup

After verification, clean up **only** what you started:

1. **Stop servers** (if you started them; not if the user is running them externally)
2. **Keep evidence** in `/opt/cursor/artifacts/`
3. **Optionally reset database** (only if explicitly requested): `dropdb deltaresume && createdb deltaresume`

```bash
# Stop servers (if you started them)
kill $BACKEND_PID $FRONTEND_PID 2>/dev/null

# Confirm evidence survived
ls -lh /opt/cursor/artifacts/
```

**Do not:**
- Delete `/opt/cursor/artifacts/`
- Stop servers the user is running externally
- Truncate database tables unless explicitly asked

## Helpers

### `helpers/check-health.sh`

```bash
#!/usr/bin/env bash
set -euo pipefail

echo "Checking backend..."
if curl -sf http://localhost:5100/api/health | grep -q '"status":"healthy"'; then
  echo "✓ Backend is healthy"
else
  echo "✗ Backend is not responding"
  exit 1
fi

echo "Checking frontend..."
if curl -sf -o /dev/null -w "%{http_code}" http://localhost:5200 | grep -q '^200$'; then
  echo "✓ Frontend is serving"
else
  echo "✗ Frontend is not responding"
  exit 1
fi

echo "Checking database..."
if psql -d deltaresume -c "\dt" 2>/dev/null | grep -q credit_usage; then
  echo "✓ Database is accessible"
else
  echo "✗ Database is not accessible or tables missing"
  exit 1
fi

echo "Checking Anthropic key..."
if [ -n "${ANTHROPIC_API_KEY:-}" ]; then
  echo "✓ ANTHROPIC_API_KEY is set"
else
  echo "✗ ANTHROPIC_API_KEY is missing"
  exit 1
fi

echo ""
echo "All health checks passed ✓"
```

**Usage:** `bash /agent/repos/delta-resume/.cursor/skills/verify-delta-resume/helpers/check-health.sh`

### `helpers/drive-guest-tailor.mjs`

Playwright script to drive a guest tailor run end-to-end.

```javascript
#!/usr/bin/env node
import { chromium } from 'playwright';
import { writeFileSync } from 'fs';

const RESUME_TEXT = `Jane Doe
Senior Software Engineer

EXPERIENCE
Acme Corp — Backend Engineer (2020-2024)
• Built scalable REST APIs serving 10M+ requests/day
• Led team of 5 engineers across 3 time zones
• Reduced API latency by 40% through caching and optimization`;

const JOB_DESCRIPTION = `Senior Backend Engineer

We're looking for an experienced backend engineer to join our platform team. You'll design and build APIs, work with distributed systems, and mentor junior engineers.

Requirements:
- 5+ years backend development
- Strong API design skills
- Experience with high-scale systems
- Leadership experience`;

async function main() {
  console.log('Launching browser...');
  const browser = await chromium.launch({ headless: false });
  const context = await browser.newContext({
    viewport: { width: 1280, height: 900 },
    recordVideo: { dir: '/tmp/playwright-videos', size: { width: 1280, height: 900 } }
  });
  const page = await context.newPage();

  console.log('Navigating to app...');
  await page.goto('http://localhost:5200');
  await page.waitForLoadState('networkidle');

  // Go to tool page
  console.log('Clicking "Try free"...');
  const tryFreeButton = page.locator('role=button[name=/try free/i]').or(page.locator('role=link[name=/get started/i]'));
  await tryFreeButton.first().click();
  await page.waitForURL('**/app');

  // Fill resume
  console.log('Filling resume...');
  const resumeBox = page.locator('textarea').first();
  await resumeBox.fill(RESUME_TEXT);

  // Fill job description
  console.log('Filling job description...');
  const jobBox = page.locator('textarea').nth(1);
  await jobBox.fill(JOB_DESCRIPTION);

  // Screenshot before tailor
  await page.screenshot({ path: '/opt/cursor/artifacts/before-tailor.png', fullPage: true });

  // Click Tailor
  console.log('Clicking Tailor Resume...');
  await page.click('.tailor-button');

  // Wait for results (up to 60s)
  console.log('Waiting for results...');
  await page.waitForSelector('text=/coverage|tailored/i', { timeout: 60000 });

  // Screenshot results
  await page.screenshot({ path: '/opt/cursor/artifacts/after-tailor.png', fullPage: true });

  // Accept first change by clicking revert button (toggles to reverted, click again to accept)
  console.log('Testing accept/revert...');
  const firstRevert = page.locator('role=button').filter({ hasText: /revert|undo/i }).first();
  if (await firstRevert.count() > 0) {
    await firstRevert.click();
    await page.waitForTimeout(500);
    await page.screenshot({ path: '/opt/cursor/artifacts/after-revert.png', fullPage: true });
  }

  // Switch to Cover Letter tab
  console.log('Switching to Cover Letter tab...');
  const coverLetterTab = page.locator('role=tab[name=/cover letter/i]');
  if (await coverLetterTab.count() > 0) {
    await coverLetterTab.click();
    await page.waitForTimeout(1000);
    await page.screenshot({ path: '/opt/cursor/artifacts/cover-letter.png', fullPage: true });
  }

  // Close and save video
  console.log('Closing browser...');
  await context.close();

  // Copy video to artifacts
  const videoPath = await page.video().path();
  const artifactVideoPath = '/opt/cursor/artifacts/guest-tailor-run.webm';
  writeFileSync(artifactVideoPath, await page.video().saveAs(artifactVideoPath));
  console.log(`Video saved to ${artifactVideoPath}`);

  await browser.close();

  console.log('✓ Guest tailor run complete. Evidence in /opt/cursor/artifacts/');
}

main().catch((err) => {
  console.error(err);
  process.exit(1);
});
```

**Usage:** `node /agent/repos/delta-resume/.cursor/skills/verify-delta-resume/helpers/drive-guest-tailor.mjs`

(Requires `npx playwright install chromium` first.)

### `helpers/verify-db-side-effects.sh`

```bash
#!/usr/bin/env bash
set -euo pipefail

echo "Checking credit_usage table..."
psql -d deltaresume -c "SELECT id, feature, status, plan, used_at FROM credit_usage ORDER BY used_at DESC LIMIT 5;" -x

echo ""
echo "Checking tailor_runs table (signed-in users only)..."
psql -d deltaresume -c "SELECT id, owner_key, company_name, created_at FROM tailor_runs ORDER BY created_at DESC LIMIT 5;" -x

echo ""
echo "Checking saved_resumes table (signed-in users only)..."
psql -d deltaresume -c "SELECT id, name, created_at FROM saved_resumes ORDER BY created_at DESC LIMIT 3;" -x

echo ""
echo "✓ Database verification complete"
```

**Usage:** `bash /agent/repos/delta-resume/.cursor/skills/verify-delta-resume/helpers/verify-db-side-effects.sh`

---

## Quick Start

```bash
# 1. Doctor
bash /agent/repos/delta-resume/.cursor/skills/verify-delta-resume/helpers/check-health.sh

# 2. Install Playwright (once)
cd /agent/repos/delta-resume && npx playwright install chromium

# 3. Drive a feature
node /agent/repos/delta-resume/.cursor/skills/verify-delta-resume/helpers/drive-guest-tailor.mjs

# 4. Verify DB
bash /agent/repos/delta-resume/.cursor/skills/verify-delta-resume/helpers/verify-db-side-effects.sh

# 5. Check evidence
ls -lh /opt/cursor/artifacts/
```

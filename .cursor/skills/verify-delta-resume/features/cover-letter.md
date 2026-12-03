# Cover Letter

Every tailor run also generates a matching cover letter. It appears in a second tab ("Cover Letter") in the results panel. The cover letter is generated in parallel with the resume tailoring and usually finishes within seconds.

For **Pro users**, there's a settings panel to adjust tone (Professional, Enthusiastic, Casual) and length (Short, Medium, Long).

## Sub-features

- **Cover Letter tab**: Appears after a successful tailor run
- **Generated text**: 2–4 paragraphs matching the job description
- **Pro settings** (Pro only):
  - Tone dropdown: Professional (default), Enthusiastic, Casual
  - Length dropdown: Short, Medium (default), Long
  - Settings persist per user (saved in `user_settings` table)
- **Regenerate**: After changing settings, click "Regenerate" to generate a new cover letter
- **Copy to clipboard**: Copy the full cover letter text

## How to get to it (user POV)

1. Complete a tailor run (guest or signed-in)
2. Wait for results to load
3. Click the "Cover Letter" tab (second tab in the results panel)
4. See the generated cover letter
5. (Pro users) Adjust tone/length settings and click "Regenerate"

## Driving it with Playwright

```typescript
// ... after a successful tailor run (see guest-tailor-run.md)

// Switch to Cover Letter tab
await page.click('role=tab[name=/cover letter/i]');
await page.waitForTimeout(1000); // Wait for tab content to render

// Verify cover letter text is present
const coverLetterContent = page.locator('text=/dear hiring manager|to whom it may concern/i');
await expect(coverLetterContent).toBeVisible({ timeout: 5000 });

// Screenshot
await page.screenshot({ path: '/opt/cursor/artifacts/cover-letter-tab.png', fullPage: true });

// (Pro users only) Change settings
// Note: Settings panel only visible if user is Pro
const toneDropdown = page.locator('role=combobox[name=/tone/i]');
if (await toneDropdown.count() > 0) {
  await toneDropdown.click();
  await page.click('role=option[name="Enthusiastic"]');
  
  const lengthDropdown = page.locator('role=combobox[name=/length/i]');
  await lengthDropdown.click();
  await page.click('role=option[name="Long"]');
  
  // Click Regenerate
  await page.click('role=button[name=/regenerate/i]');
  
  // Wait for new cover letter (spinner or status change)
  await page.waitForSelector('text=/generating/i', { timeout: 2000 });
  await page.waitForSelector('text=/generated|cover letter/i', { timeout: 30000 });
  
  await page.screenshot({ path: '/opt/cursor/artifacts/cover-letter-regenerated.png', fullPage: true });
}

// Copy to clipboard
const copyButton = page.locator('role=button').filter({ hasText: /copy/i });
await copyButton.click();
await page.waitForTimeout(500);
```

### Key Selectors

- **Cover Letter tab**: `role=tab[name=/cover letter/i]`
- **Cover letter text**: Large text block in the tab panel (usually inside a Card or Paper)
- **Tone dropdown** (Pro): `role=combobox[name=/tone/i]` or Mantine Select with label "Tone"
- **Length dropdown** (Pro): `role=combobox[name=/length/i]` or Mantine Select with label "Length"
- **Regenerate button** (Pro): `role=button[name=/regenerate/i]`
- **Copy button**: `role=button` with Tooltip "Copy cover letter" or IconCopy

## Gotchas

- **Cover letter runs in parallel**: The backend starts the cover letter generation at the same time as the resume tailoring. It usually finishes first (10–20s). The tab becomes clickable once the cover letter is ready.
- **Error state**: If the cover letter generation fails (Anthropic API error, timeout), the tab shows an error message and a "Retry" button. The resume results are still shown (tailor and cover letter are independent).
- **Pro settings panel**: Only visible if `credits.plan === 'pro'` (or `user.public_metadata.lifetimePro === true`). For non-Pro users, the settings panel is hidden and defaults are used (Professional, Medium).
- **Settings persistence**: When a Pro user changes tone/length, the backend saves it to `user_settings` table. The next tailor run uses the saved settings as defaults.
- **Clerk keys required for Pro testing**: To test Pro settings, you need Clerk test keys and a user with Pro entitlement. Use Clerk's test mode and set `publicMetadata.lifetimePro = true` on a test user, or create a test subscription.

## Verification

After generating a cover letter:

1. **Check database**: The same `credit_usage` row that recorded the tailor run also includes `cover_letter_input_tokens` and `cover_letter_output_tokens` (token counts for the cover letter Anthropic call).

```bash
psql -d deltaresume -c "SELECT id, feature, cover_letter_input_tokens, cover_letter_output_tokens FROM credit_usage ORDER BY used_at DESC LIMIT 1;"
```

2. **Backend logs**: Confirm two Anthropic API calls (one for tailor, one for cover letter).

3. **Pro settings** (if testing Pro): Check `user_settings` table for saved tone/length.

```bash
psql -d deltaresume -c "SELECT user_id, cover_letter_tone, cover_letter_length FROM user_settings WHERE user_id='<user-id>';"
```

4. **Screenshots**: `cover-letter-tab.png`, `cover-letter-regenerated.png` (if Pro).

5. **Analytics** (if GA4 is enabled): Event `cover_letter_view` or similar.

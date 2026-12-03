# Export

Export the tailored resume in DOCX or PDF format. Guests can **copy** the tailored resume text to clipboard, but DOCX/PDF export is gated (requires sign-up). Signed-in users (free or Pro) can export.

The app supports two export variants:
- **Keep formatting** (default): Exports the tailored resume with the user's original DOCX formatting (if they uploaded a DOCX file).
- **Clean formatting**: Exports a clean, plain-text version without the original styles.

For PDF export, the backend uses LibreOffice (`soffice`) for high-quality conversion. If LibreOffice is unavailable, the frontend falls back to a client-side image-based PDF (lower quality).

## Sub-features

- **Copy to clipboard**: Copies the tailored resume text (plain text) to clipboard
- **Export DOCX (keep formatting)**: Preserves the user's original DOCX styles and layout
- **Export DOCX (clean formatting)**: Plain, clean DOCX with standard styles
- **Export PDF (keep formatting)**: Converts the DOCX (keep) to PDF via LibreOffice
- **Export PDF (clean formatting)**: Converts the DOCX (clean) to PDF via LibreOffice
- **Guest gating**: Guests cannot export DOCX/PDF; clicking export opens the paywall (sign-up prompt)
- **Fit to one page**: Option to adjust font size/spacing to fit resume on one page (Pro feature or general)

## How to get to it (user POV)

1. Complete a tailor run (guest or signed-in)
2. Review the results panel (Resume tab)
3. Click the "Download" or "Export" button (top-right of results panel)
4. Export menu opens:
   - **Copy to clipboard** (available to guests)
   - **Export DOCX (keep formatting)** (gated for guests)
   - **Export PDF (keep formatting)** (gated for guests)
   - **Export DOCX (clean formatting)** (gated for guests)
   - **Export PDF (clean formatting)** (gated for guests)
5. For guests: Clicking any export option opens the paywall (sign-up prompt: "Create a free account to export")
6. For signed-in users: Clicking export downloads the file

## Driving it with Playwright

### Copy to clipboard (guest)

```typescript
// ... after a successful tailor run

// Open export menu
await page.click('role=button[name=/download|export/i]');
await page.waitForSelector('role=menu', { timeout: 2000 });

// Click Copy
await page.click('role=menuitem[name=/copy/i]');

// Verify clipboard (Playwright can read clipboard)
const clipboardText = await page.evaluate(() => navigator.clipboard.readText());
expect(clipboardText).toContain('Jane Doe'); // Or some expected resume text

await page.screenshot({ path: '/opt/cursor/artifacts/export-menu-copy.png', fullPage: true });
```

### Export gated (guest)

```typescript
// ... after a successful tailor run as guest

// Open export menu
await page.click('role=button[name=/download|export/i]');
await page.waitForSelector('role=menu', { timeout: 2000 });

// Try to export DOCX
await page.click('role=menuitem[name=/DOCX/i]'); // Or look for "Create a free account to export"

// Paywall opens
await page.waitForSelector('role=dialog', { timeout: 5000 });

const signUpPrompt = page.locator('text=/create a free account to export/i');
await expect(signUpPrompt).toBeVisible();

await page.screenshot({ path: '/opt/cursor/artifacts/export-gated-paywall.png', fullPage: true });

// Close paywall
await page.click('role=button[name=/close/i]');
```

### Export DOCX (signed-in user)

```typescript
// ... after a successful tailor run as signed-in user

// Open export menu
await page.click('role=button[name=/download|export/i]');
await page.waitForSelector('role=menu', { timeout: 2000 });

// Click Export DOCX (keep formatting)
await page.click('role=menuitem[name=/DOCX.*keep/i]'); // Or just "DOCX" if only one DOCX option

// Wait for download
const downloadPromise = page.waitForEvent('download', { timeout: 5000 });
const download = await downloadPromise;

// Verify download
expect(download.suggestedFilename()).toMatch(/\.docx$/i);
await download.saveAs(`/opt/cursor/artifacts/${download.suggestedFilename()}`);

console.log(`Downloaded: ${download.suggestedFilename()}`);
```

### Export PDF (signed-in user)

```typescript
// ... after a successful tailor run as signed-in user

// Open export menu
await page.click('role=button[name=/download|export/i]');
await page.waitForSelector('role=menu', { timeout: 2000 });

// Click Export PDF (keep formatting)
await page.click('role=menuitem[name=/PDF.*keep/i]');

// Wait for download (PDF conversion may take a few seconds)
const downloadPromise = page.waitForEvent('download', { timeout: 10000 });
const download = await downloadPromise;

// Verify download
expect(download.suggestedFilename()).toMatch(/\.pdf$/i);
await download.saveAs(`/opt/cursor/artifacts/${download.suggestedFilename()}`);

console.log(`Downloaded: ${download.suggestedFilename()}`);
```

### Key Selectors

- **Export button**: `role=button[name=/download|export/i]`
- **Export menu**: `role=menu` (Mantine Menu dropdown)
- **Copy menu item**: `role=menuitem[name=/copy/i]`
- **DOCX menu item**: `role=menuitem[name=/DOCX/i]`
- **PDF menu item**: `role=menuitem[name=/PDF/i]`
- **Keep formatting option**: `role=menuitem[name=/keep formatting/i]`
- **Clean formatting option**: `role=menuitem[name=/clean formatting/i]`
- **Sign-up prompt** (guest): Text matching "Create a free account to export"

## Gotchas

- **Export gating**: Guests can copy to clipboard, but DOCX/PDF export is gated. Clicking export opens the paywall. After signing up, the user can export.
- **LibreOffice required for PDF**: The backend's PDF conversion endpoint (`POST /api/convert-pdf`) requires LibreOffice (`soffice`) to be installed. If unavailable, the backend returns 503, and the frontend falls back to a client-side PDF (uses `html2canvas` to render the resume as images, then embeds in a PDF). The fallback PDF is lower quality (text is not selectable).
  - On macOS: `brew install --cask libreoffice`, then set `SOFFICE_PATH=/Applications/LibreOffice.app/Contents/MacOS/soffice`
  - On Linux: `apt install libreoffice` or `yum install libreoffice`
- **Keep formatting requires DOCX upload**: If the user pasted plain text (no DOCX file attached), the "keep formatting" option exports a clean DOCX (no original styles to preserve). The app shows both options, but they produce the same output in this case.
- **Download event**: Playwright's `page.waitForEvent('download')` captures the download. Use `download.saveAs()` to save the file for verification.
- **Fit to one page**: The export menu includes a "Fit to one page" toggle (adjusts font size/spacing). This is a frontend-only feature (doesn't require backend changes). The exported DOCX/PDF reflects the adjusted layout.
- **Export filename**: The filename is `<resume-name>-<company-name>.docx` (or `.pdf`). E.g. `Jane-Doe-Resume-Acme-Corp.docx`.

## Verification

After export:

1. **Check downloaded file**: Verify the DOCX or PDF exists in `/opt/cursor/artifacts/` and is not corrupt.

```bash
# Verify DOCX (should be a valid zip file)
unzip -t /opt/cursor/artifacts/Jane-Doe-Resume-Acme-Corp.docx

# Verify PDF (should have a PDF header)
file /opt/cursor/artifacts/Jane-Doe-Resume-Acme-Corp.pdf
head -c 8 /opt/cursor/artifacts/Jane-Doe-Resume-Acme-Corp.pdf | grep '%PDF'
```

2. **Backend logs**: For PDF export, confirm the backend called LibreOffice (`soffice`) and the conversion succeeded. Logs show `Converting DOCX to PDF via LibreOffice` or similar.

3. **Fallback PDF** (if LibreOffice unavailable): The frontend logs a warning: `LibreOffice unavailable, using client-side PDF`. The downloaded PDF is an image-based PDF (not text-selectable).

4. **Copy to clipboard**: Verify the clipboard contains the tailored resume text (not the original text).

5. **Analytics** (if GA4 is enabled):
   - Event `export_click` with format (`docx`, `pdf`) and variant (`keep`, `clean`)
   - Event `copy_success` (for copy to clipboard)

6. **Guest gating**: Verify guests cannot export (paywall opens) but can copy.

7. **Screenshots**: `export-menu-copy.png`, `export-gated-paywall.png`.

#!/usr/bin/env node
import { chromium } from 'playwright';
import { writeFileSync, mkdirSync } from 'fs';
import { dirname } from 'path';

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

// Ensure artifacts directory exists
mkdirSync('/opt/cursor/artifacts', { recursive: true });

async function main() {
  console.log('Launching browser...');
  const browser = await chromium.launch({ headless: false });
  const context = await browser.newContext({
    viewport: { width: 1280, height: 900 },
    recordVideo: { dir: '/tmp/playwright-videos', size: { width: 1280, height: 900 } }
  });
  const page = await context.newPage();

  try {
    console.log('Navigating to app...');
    await page.goto('http://localhost:5200');
    await page.waitForLoadState('networkidle');

    // Go to tool page
    console.log('Clicking "Try free"...');
    const tryFreeButton = page.locator('role=button[name=/try free/i]').or(page.locator('role=link[name=/get started/i]'));
    if (await tryFreeButton.count() > 0) {
      await tryFreeButton.first().click();
      await page.waitForURL('**/app', { timeout: 10000 }).catch(() => {
        console.log('Already on /app or manual navigation needed');
      });
    }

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
    console.log('Screenshot saved: before-tailor.png');

    // Click Tailor
    console.log('Clicking Tailor Resume...');
    await page.click('.tailor-button');

    // Wait for results (up to 60s)
    console.log('Waiting for results (this may take 30-60 seconds)...');
    await page.waitForSelector('text=/coverage|tailored|requirements/i', { timeout: 90000 });

    // Screenshot results
    await page.screenshot({ path: '/opt/cursor/artifacts/after-tailor.png', fullPage: true });
    console.log('Screenshot saved: after-tailor.png');

    // Try to find and toggle a revert button
    console.log('Testing accept/revert...');
    const revertButtons = page.locator('role=button').filter({ hasText: /revert|undo/i });
    if (await revertButtons.count() > 0) {
      await revertButtons.first().click();
      await page.waitForTimeout(500);
      await page.screenshot({ path: '/opt/cursor/artifacts/after-revert.png', fullPage: true });
      console.log('Screenshot saved: after-revert.png');
    } else {
      console.log('No revert buttons found (possibly no changes suggested)');
    }

    // Switch to Cover Letter tab
    console.log('Switching to Cover Letter tab...');
    const coverLetterTab = page.locator('role=tab[name=/cover letter/i]');
    if (await coverLetterTab.count() > 0) {
      await coverLetterTab.click();
      await page.waitForTimeout(1000);
      await page.screenshot({ path: '/opt/cursor/artifacts/cover-letter.png', fullPage: true });
      console.log('Screenshot saved: cover-letter.png');
    } else {
      console.log('Cover Letter tab not found');
    }

    // Close and save video
    console.log('Closing browser...');
    await page.close();
    await context.close();

    // Copy video to artifacts
    const videoPath = await page.video()?.path();
    if (videoPath) {
      const artifactVideoPath = '/opt/cursor/artifacts/guest-tailor-run.webm';
      const fs = await import('fs');
      fs.copyFileSync(videoPath, artifactVideoPath);
      console.log(`Video saved to ${artifactVideoPath}`);
    }

    await browser.close();

    console.log('\n✓ Guest tailor run complete. Evidence in /opt/cursor/artifacts/');
  } catch (error) {
    console.error('Error during test:', error);
    await page.screenshot({ path: '/opt/cursor/artifacts/error-screenshot.png', fullPage: true });
    await browser.close();
    process.exit(1);
  }
}

main().catch((err) => {
  console.error(err);
  process.exit(1);
});

// SPDX-FileCopyrightText: 2026 Lukas Körber
// SPDX-License-Identifier: AGPL-3.0-only

// Accessibility guard: axe-core against the public pages (sign-in, registration) of the published client,
// in both themes and at phone and desktop width. Serious and critical violations fail the build, so a
// regression on these pages cannot merge. Signed-in pages need an API and a session and are not covered
// yet (see CONTRIBUTING.md "Accessibility").

import { test, expect } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';

const pages = ['/login', '/register'];
const themes = ['light', 'dark']; // the client follows prefers-color-scheme until the user picks one
const viewports = [
  { name: 'phone-320', width: 320, height: 640 },
  { name: 'desktop-1280', width: 1280, height: 800 },
];

// Violations that are known and owned by a later accessibility PR. Each entry silences ONE axe rule for
// the elements matching ONE selector (the violating element or an ancestor of it) - never a rule
// globally and never a whole page. Remove the entry together with its fix.
const KNOWN = [
  {
    rule: 'color-contrast',
    selector: '.btn-primary',
    reason: 'white text on the accent colour is 3.28:1 in both themes (audit W-V2) - PR 2, --on-accent token',
  },
  {
    rule: 'color-contrast',
    selector: '.public-legal',
    reason: 'the privacy and imprint links use the accent colour as text, 2.9:1 on the light theme (audit W-V1) - PR 2, --accent-text token',
  },
];

const blocking = (violation) => violation.impact === 'serious' || violation.impact === 'critical';

// Is this violating node covered by a KNOWN entry? Axe reports a CSS selector path per node; resolve it in
// the page and test the element and its ancestors against the entry's selector.
async function isKnown(page, violation, node) {
  for (const k of KNOWN) {
    if (k.rule !== violation.id) continue;
    const covered = await page.evaluate(
      ([target, selector]) => !!document.querySelector(target)?.closest(selector),
      [node.target[node.target.length - 1], k.selector],
    );
    if (covered) return true;
  }
  return false;
}

for (const path of pages) {
  for (const theme of themes) {
    for (const vp of viewports) {
      test(`${path} (${theme}, ${vp.name}) has no serious or critical axe violations`, async ({ browser }) => {
        const context = await browser.newContext({
          colorScheme: theme,
          viewport: { width: vp.width, height: vp.height },
          serviceWorkers: 'block',
        });
        const page = await context.newPage();
        await page.goto(path);
        // The page is rendered once Blazor has replaced the boot screen: its h1 is there.
        await expect(page.locator('main h1')).toBeVisible();
        await expect(page.locator('.boot-screen')).toHaveCount(0);
        // Make sure the emulated colour scheme really reached the page: a light page is bright, a dark one is not.
        const luminance = await page.evaluate(() => {
          const [r, g, b] = getComputedStyle(document.body).backgroundColor.match(/\d+(\.\d+)?/g).map(Number);
          return (0.2126 * r + 0.7152 * g + 0.0722 * b) / 255;
        });
        if (theme === 'light') expect(luminance).toBeGreaterThan(0.6);
        else expect(luminance).toBeLessThan(0.4);

        const results = await new AxeBuilder({ page })
          .withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa', 'best-practice'])
          .analyze();

        const failures = [];
        for (const v of results.violations.filter(blocking)) {
          const nodes = [];
          for (const n of v.nodes) if (!(await isKnown(page, v, n))) nodes.push(n);
          if (nodes.length > 0) failures.push({ ...v, nodes });
        }

        expect(
          failures.map((v) => `${v.id} (${v.impact}): ${v.help}\n  ` + v.nodes.map((n) => n.target.join(' ')).join('\n  ')),
          'serious/critical axe violations',
        ).toEqual([]);
        await context.close();
      });
    }
  }
}
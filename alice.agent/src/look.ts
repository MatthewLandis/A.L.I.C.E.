// Lets Claude SEE ALICE's page: opens it in a hidden Edge window, takes a screenshot,
// and notes any errors the page printed (like the red lines in the browser's console).
//
// Safety: Claude only gives a page path like "/" or "/memory". The address is always ALICE's own
// app (ALICE_APP_URL), so this can't be used to visit other websites. It only looks — it never
// clicks or types — so it can't send messages or change anything.

import { chromium } from 'playwright-core';

export interface LookOptions {
  page: string;       // e.g. "/" (the chat) or "/memory"
  width: number;      // window size in pixels
  height: number;
  chatId?: number;    // open this saved chat (the page remembers the last chat in localStorage)
}

export interface LookResult {
  png: string;        // the screenshot, as base64
  title: string;
  errors: string[];   // console errors and failed requests
}

// Turns Claude's path into a full address on ALICE's app, or throws if it points anywhere else.
export function pageUrl(appUrl: string, pagePath: string): URL {
  if (!pagePath.startsWith('/') || pagePath.startsWith('//') || pagePath.includes('\\'))
    throw new Error(`Give a path on ALICE's app that starts with "/", like "/" or "/memory" (got "${pagePath}").`);
  const app = new URL(appUrl);
  const url = new URL(pagePath, app);
  if (url.origin !== app.origin) throw new Error('Only pages of ALICE\'s own app can be opened.');
  return url;
}

// Keeps sizes sensible: from phone width (320) up to a big monitor (1920 × 1600).
export function clampSize(width: number, height: number) {
  const clamp = (n: number, min: number, max: number) => Math.round(Math.min(max, Math.max(min, n || min)));
  return { width: clamp(width, 320, 1920), height: clamp(height, 300, 1600) };
}

export async function lookAtPage(appUrl: string, options: LookOptions): Promise<LookResult> {
  const url = pageUrl(appUrl, options.page);
  const { width, height } = clampSize(options.width, options.height);

  // A fresh, private Edge window every time (no cookies or history from your own browsing).
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  try {
    const context = await browser.newContext({
      viewport: { width, height },
      ignoreHTTPSErrors: true, // the dev server uses a local development certificate
    });
    const page = await context.newPage();

    if (options.chatId !== undefined) {
      const id = String(options.chatId);
      await page.addInitScript((chat) => localStorage.setItem('alice.conversationId', chat), id);
    }

    const errors: string[] = [];
    page.on('console', (m) => { if (m.type() === 'error') errors.push(m.text().slice(0, 300)); });
    page.on('pageerror', (e) => errors.push(e.message.slice(0, 300)));
    page.on('requestfailed', (r) => errors.push(`Request failed: ${r.url()} (${r.failure()?.errorText ?? 'unknown'})`));

    try {
      await page.goto(url.href, { waitUntil: 'load', timeout: 20_000 });
    } catch (e) {
      throw new Error(`Couldn't open ${url.href}. Is ALICE's app running? (${(e as Error).message.split('\n')[0]})`);
    }
    // Let the page fetch its data (chats, messages) and draw it.
    await page.waitForLoadState('networkidle', { timeout: 5_000 }).catch(() => { /* the dev server's live-reload connection never goes idle */ });
    await page.waitForTimeout(500);

    const png = (await page.screenshot({ type: 'png' })).toString('base64');
    return { png, title: await page.title(), errors: errors.slice(0, 20) };
  } finally {
    await browser.close();
  }
}

// Browser tests for the phone page, run against the real Taildrop server (tools/DevHost) in an iPhone-sized
// Chromium. Prerequisites:
//   dotnet build tools/DevHost
//   TAILDROP_SAMPLES_DIR=/tmp/samples dotnet test Taildrop.Core.Tests --filter SamplePhotos   (photos and the fake camera video)
//   npm install --prefix tools/e2e && node tools/e2e/phone.e2e.mjs
// Environment: SAMPLES (default /tmp/samples), SHOTS (screenshot folder, default /tmp/shots), PORT (default: random),
// CHROMIUM or CHROMIUM_PATH (a Chromium to use instead of the one Playwright downloads).

import assert from 'node:assert/strict';
import { spawn } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium, devices } from 'playwright-core';

const here = path.dirname(fileURLToPath(import.meta.url));
const root = path.resolve(here, '..', '..');
const SAMPLES = process.env.SAMPLES || process.env.TAILDROP_SAMPLES_DIR || '/tmp/samples';
const SHOTS = process.env.SHOTS || '/tmp/shots';
const PORT = Number(process.env.PORT || 20000 + Math.floor(Math.random() * 20000));
const INBOX = fs.mkdtempSync(path.join(os.tmpdir(), 'Taildrop-e2e-'));
fs.mkdirSync(SHOTS, { recursive: true });

const sample = name => path.join(SAMPLES, name);
const inbox = () => fs.readdirSync(INBOX).filter(name => !name.startsWith('.') && fs.statSync(path.join(INBOX, name)).isFile());
const scans = () => inbox().filter(name => name.startsWith('Scan ') && name.endsWith('.jpg'));
const pdfs = () => inbox().filter(name => name.endsWith('.pdf'));
/** Page count and page sizes (points) of a PDF in the inbox. */
const pdfPages = name => {
  const text = fs.readFileSync(path.join(INBOX, name), 'latin1');
  return {
    count: Number(text.match(/\/Type \/Pages \/Kids \[[^\]]*\] \/Count (\d+)/)[1]),
    sizes: [...text.matchAll(/\/MediaBox \[0 0 ([\d.]+) ([\d.]+)\]/g)].map(m => `${m[1]}x${m[2]}`),
    bits: [...text.matchAll(/\/BitsPerComponent (\d)/g)].map(m => Number(m[1]))
  };
};
const sizeOf = name => fs.statSync(path.join(INBOX, name)).size;

// ---------- server ----------

const host = spawn('dotnet', [path.join(root, 'tools/DevHost/bin/Debug/net8.0/DevHost.dll'), '--port', String(PORT), '--inbox', INBOX], { stdio: ['pipe', 'pipe', 'pipe'] });
host.stderr.on('data', data => process.stderr.write(`[server] ${data}`));

// The DevHost stands in for the desktop window's Share card: "send <text>", "copy", "dismiss", "list",
// "file <path>" (Send files), "unfile" (take the newest back).
const pcLines = [];
let pcBuffer = '';
host.stdout.on('data', data => {
  pcBuffer += data;
  const lines = pcBuffer.split('\n');
  pcBuffer = lines.pop();
  pcLines.push(...lines.filter(line => line.startsWith('clip')));
});
async function pc(command) {
  const start = pcLines.length;
  host.stdin.write(`${command}\n`);
  const deadline = Date.now() + 5000;
  for (;;) {
    const answer = pcLines.slice(start);
    if (answer.some(line => /^clip (end|sent|copied|dismissed|none|error|offered|unfiled)/.test(line))) return answer;
    if (Date.now() > deadline) throw new Error(`DevHost did not answer "${command}"`);
    await new Promise(resolve => setTimeout(resolve, 25));
  }
}
const clipsOnPc = async () => (await (await fetch(`http://127.0.0.1:${PORT}/api/clips`)).json());
await new Promise((resolve, reject) => {
  host.stdout.on('data', data => { if (String(data).includes('dev host')) resolve(); });
  host.on('exit', code => reject(new Error(`DevHost exited early (${code})`)));
  setTimeout(() => reject(new Error('DevHost did not start')), 30000);
});
process.on('exit', () => { try { host.kill('SIGKILL'); } catch { /* already gone */ } });
const BASE = `http://127.0.0.1:${PORT}`;

// ---------- harness ----------

const results = [];
async function step(name, fn) {
  try {
    await fn();
    results.push({ name, ok: true });
    console.log(`  ok   ${name}`);
  } catch (error) {
    results.push({ name, ok: false, error });
    console.log(`  FAIL ${name}\n       ${String(error.message).split('\n').join('\n       ')}`);
    try { await currentPage?.screenshot({ path: path.join(SHOTS, `FAIL-${name.replace(/\W+/g, '-')}.png`) }); } catch { /* ignore */ }
  }
}

const phone = { ...devices['iPhone 14'] };
delete phone.defaultBrowserType;
// CHROMIUM (or CHROMIUM_PATH): use an installed browser instead of Playwright's own.
const executablePath = process.env.CHROMIUM || process.env.CHROMIUM_PATH || undefined;
const browser = await chromium.launch({ args: ['--no-sandbox'], executablePath });
let currentPage;

async function newPage(colorScheme = 'light') {
  const context = await browser.newContext({ ...phone, colorScheme, baseURL: BASE });
  const page = await context.newPage();
  page.problems = [];
  page.on('console', message => {
    // Headless Chromium warns that it won't show a file picker in a phone-sized window; the tests feed files directly.
    if (/^File chooser dialog was suppressed/.test(message.text())) return;
    if (['error', 'warning'].includes(message.type())) page.problems.push(`${message.type()}: ${message.text()}`);
  });
  page.on('pageerror', error => page.problems.push(`pageerror: ${error.message}`));
  await page.goto('/');
  await page.waitForSelector('#connection[data-state="online"]');
  currentPage = page;
  return page;
}

const shot = (page, name) => page.screenshot({ path: path.join(SHOTS, `${name}.png`) });
const visible = (page, selector) => page.locator(selector).isVisible();
/** Elements that poke out past the right/left edge of the screen (scrollWidth alone misses clipped content on mobile). */
const overflowing = page => page.evaluate(() => [...document.querySelectorAll('body *')]
  .filter(element => element.offsetParent !== null || element.closest('svg'))
  .filter(element => !element.closest('[hidden]') && !element.classList.contains('visually-hidden') && !element.closest('svg'))
  .filter(element => { const r = element.getBoundingClientRect(); return r.width > 0 && (r.right > window.innerWidth + 1 || r.left < -1); })
  .map(element => `${element.tagName.toLowerCase()}${element.id ? '#' + element.id : ''}.${element.className}`));

async function waitForSent(page, count) {
  await page.waitForFunction(n => document.querySelectorAll('#queue .row[data-state="sent"]').length >= n, count, { timeout: 30000 });
}

async function dragHandle(page, label, dx, dy) {
  const handle = page.locator(`#overlay g[aria-label="${label}"]`);
  const box = await handle.boundingBox();
  const x = box.x + box.width / 2;
  const y = box.y + box.height / 2;
  await page.mouse.move(x, y);
  await page.mouse.down();
  await page.mouse.move(x + dx / 2, y + dy / 2, { steps: 4 });
  await page.mouse.move(x + dx, y + dy, { steps: 4 });
  await shot(page, 'adjust-dragging');
  await page.mouse.up();
}

// ---------- tests ----------

console.log('\nHome screen');
let page = await newPage();

await step('clear actions, camera input opens the rear camera, files input has no restrictions', async () => {
  assert.equal(await page.locator('#scan strong').innerText(), 'Scan Document');
  assert.equal(await page.locator('#scanPdf strong').innerText(), 'Scan to PDF');
  assert.equal(await page.locator('#choose strong').innerText(), 'Send Photos or Files');
  assert.equal(await page.locator('#camera').getAttribute('capture'), 'environment');
  assert.equal(await page.locator('#camera').getAttribute('accept'), 'image/*');
  assert.equal(await page.locator('#files').getAttribute('accept'), null);
  assert.notEqual(await page.locator('#files').getAttribute('multiple'), null);
  assert.equal(await page.locator('#pill-text, #connection span').first().innerText(), 'Connected');
  await shot(page, '01-home-light');
});

await step('hit targets are at least 44pt and nothing scrolls sideways', async () => {
  const small = await page.$$eval('button', buttons => buttons
    .filter(button => button.offsetParent !== null && !button.closest('#sheet') && button.id !== 'connection')
    .map(button => ({ text: button.textContent.trim().slice(0, 30), h: button.getBoundingClientRect().height, w: button.getBoundingClientRect().width }))
    .filter(button => button.h < 44 || button.w < 44));
  assert.deepEqual(small, []);
  // the status pill is 36pt tall but its tap area is extended; check that a point just above it still hits it
  const hit = await page.evaluate(() => {
    const rect = document.querySelector('#connection').getBoundingClientRect();
    return document.elementFromPoint(rect.left + rect.width / 2, rect.top - 4)?.closest('#connection') !== null;
  });
  assert.ok(hit);
  assert.deepEqual(await overflowing(page), []);
});

console.log('\nSend Photos or Files (the original feature)');
await step('multiple files of any type upload, in order, to the inbox', async () => {
  await page.setInputFiles('#files', [sample('notes.txt'), sample('movie.mp4'), sample('a4-tilted.jpg')]);
  await page.waitForSelector('#keepOpen:not([hidden])');
  await waitForSent(page, 3);
  assert.ok(await page.locator('#keepOpen').isHidden());
  assert.deepEqual(['a4-tilted.jpg', 'movie.mp4', 'notes.txt'], inbox().sort());
  assert.equal(sizeOf('movie.mp4'), 300000);
  const names = await page.$$eval('#queue .name', nodes => nodes.map(node => node.textContent));
  assert.deepEqual(names, ['notes.txt', 'movie.mp4', 'a4-tilted.jpg']); // selection order, newest batch on top
  assert.equal(await page.locator('#summary').innerText(), '3 sent');
  await shot(page, '02-files-sent');
});

await step('same file twice never overwrites', async () => {
  await page.setInputFiles('#files', [sample('notes.txt')]);
  await waitForSent(page, 4);
  assert.ok(inbox().includes('notes (1).txt'));
});

console.log('\nText & links (one-time clipboard)');
await step('PC → phone: a link shows up by itself; Copy puts it on the clipboard and it disappears everywhere', async () => {
  await page.context().grantPermissions(['clipboard-read', 'clipboard-write']);
  assert.ok(await page.locator('#incoming').isHidden(), 'nothing from the PC yet');
  const url = 'https://www.example.com/recipes/sourdough?servings=2';
  await pc(`send ${url}`);
  await page.waitForSelector('.clip-card'); // arrives over the long poll, no refresh or tap needed
  assert.equal(await page.locator('#incoming-title').innerText(), 'From Your PC');
  const card = page.locator('.clip-card');
  assert.equal(await card.locator('.clip-kind').innerText(), 'LINK');
  assert.equal(await card.locator('.clip-text').innerText(), url);
  await page.waitForFunction(() => document.querySelector('#clipAnnounce').textContent === 'New link from your PC');
  const open = card.locator('a.clip-open');
  assert.equal(await open.getAttribute('href'), url);
  assert.equal(await open.getAttribute('target'), '_blank');
  assert.match(await open.getAttribute('rel'), /noopener/);
  await shot(page, '02b-clip-from-pc');
  await card.locator('.clip-copy').click();
  await page.waitForSelector('.clip-copy.done');
  assert.match(await page.locator('.clip-copy').innerText(), /Copied/);
  await page.waitForSelector('#incoming', { state: 'hidden' });
  assert.equal(await page.evaluate(() => navigator.clipboard.readText()), url);
  const state = await clipsOnPc();
  assert.deepEqual(state.clips, []);
  assert.deepEqual(state.done.at(-1), { id: state.done.at(-1).id, from: 'computer', how: 'copied', by: 'phone' });
});

await step('Copy also works over plain http, where the Clipboard API is missing (how the phone reaches the PC)', async () => {
  const context = await browser.newContext({ ...phone, baseURL: BASE });
  await context.grantPermissions(['clipboard-read', 'clipboard-write']);
  await context.addInitScript(() => Object.defineProperty(window, 'isSecureContext', { get: () => false }));
  const plain = await context.newPage();
  currentPage = plain;
  await plain.goto('/');
  assert.ok(await plain.locator('#clipPaste').isHidden(), 'no Paste button without clipboard access; the field’s own Paste menu does it');
  await pc('send Wi-Fi: Lakeside-5G\\npassword: correct-horse-battery-staple');
  await plain.waitForSelector('.clip-card');
  assert.equal(await plain.locator('.clip-kind').innerText(), 'TEXT');
  assert.equal(await plain.locator('.clip-open').count(), 0, 'plain text has no Open');
  await plain.locator('.clip-copy').click();
  await plain.waitForSelector('#incoming', { state: 'hidden' });
  assert.equal(await plain.evaluate(() => navigator.clipboard.readText()), 'Wi-Fi: Lakeside-5G\npassword: correct-horse-battery-staple');
  await context.close();
  currentPage = page;
});

await step('phone → PC: paste and Send; it waits until the PC copies it, says so, then goes away', async () => {
  assert.ok(await page.locator('#clipSend').isDisabled(), 'nothing to send yet');
  const text = 'Meet at 7 — https://maps.example.com/place/123';
  await page.fill('#clipText', text);
  assert.ok(await page.locator('#clipSend').isEnabled());
  await page.click('#clipSend');
  await page.waitForSelector('#outgoing .clip-row');
  assert.equal(await page.inputValue('#clipText'), '');
  assert.equal(await page.locator('#outgoing .status').innerText(), 'Waiting for your PC…');
  assert.ok((await pc('list')).some(line => line.startsWith('clip phone') && line.endsWith(text)));
  await shot(page, '02c-clip-to-pc-waiting');
  const copied = await pc('copy');
  assert.ok(copied[0].endsWith(text));
  await page.waitForFunction(() => document.querySelector('#outgoing .status')?.textContent === 'Copied on your PC');
  await shot(page, '02d-clip-copied-on-pc');
  await page.waitForSelector('#outgoing', { state: 'hidden', timeout: 6000 });
});

await step('dismiss (from the PC) and cancel (from the phone) take a clip away on both sides', async () => {
  await pc('send something I changed my mind about');
  await page.waitForSelector('.clip-card');
  await page.click('.clip-dismiss');
  await page.waitForSelector('#incoming', { state: 'hidden' });
  assert.deepEqual((await clipsOnPc()).clips, []);

  await page.fill('#clipText', 'oops, wrong thing');
  await page.click('#clipSend');
  await page.waitForSelector('#outgoing .clip-row');
  await page.click('#outgoing .btn');
  await page.waitForSelector('#outgoing', { state: 'hidden' });
  assert.deepEqual((await clipsOnPc()).clips, []);

  // and if the PC dismisses something the phone sent, the phone says so
  await page.fill('#clipText', 'not needed');
  await page.click('#clipSend');
  await page.waitForSelector('#outgoing .clip-row');
  await pc('dismiss');
  await page.waitForFunction(() => document.querySelector('#outgoing .status')?.textContent === 'Dismissed on your PC');
  await page.waitForSelector('#outgoing', { state: 'hidden', timeout: 6000 });
});

await step('long text shows its first lines with Show all; everything is still a 44pt target and fits the screen', async () => {
  const lines = Array.from({ length: 14 }, (_, i) => `Line ${i + 1} of a longer note that was copied on the PC`).join('\\n');
  await pc(`send ${lines}`);
  await pc('send https://example.org/a-second-thing');
  await page.waitForFunction(() => document.querySelectorAll('.clip-card').length === 2);
  assert.equal(await page.locator('#incomingCount').innerText(), '2 waiting');
  const long = page.locator('.clip-card').nth(1);
  assert.ok(await long.locator('.clip-more').isVisible());
  await shot(page, '02e-clips-two-waiting');
  const small = await page.$$eval('#incoming button, #incoming a, #composer button', elements => elements
    .filter(element => element.offsetParent !== null)
    .map(element => ({ text: element.textContent.trim().slice(0, 20) || element.getAttribute('aria-label'), h: element.getBoundingClientRect().height, w: element.getBoundingClientRect().width }))
    .filter(element => element.h < 44 || element.w < 44));
  assert.deepEqual(small, []);
  assert.deepEqual(await overflowing(page), []);
  await long.locator('.clip-more').click();
  assert.ok(!(await long.locator('.clip-text').getAttribute('class')).includes('clamped'));
  await long.locator('.clip-copy').click();
  await page.locator('.clip-card').first().locator('.clip-dismiss').click();
  await page.waitForSelector('#incoming', { state: 'hidden' });
  assert.equal((await page.evaluate(() => navigator.clipboard.readText())).split('\n').length, 14);
});

console.log('\nFiles from the PC');

/**
 * A phone browser on a secure page, with a share sheet: navigator.share is a stand-in that records what it was handed
 * (headless Chromium has none). window.shareAnswer = 'AbortError' or 'NotAllowedError' makes the next share fail so.
 */
async function sharingPhone() {
  const context = await browser.newContext({ ...phone, baseURL: BASE });
  await context.grantPermissions(['clipboard-read', 'clipboard-write']);
  await context.addInitScript(() => {
    window.shared = [];
    window.shareAnswer = null;
    navigator.canShare = data => Array.isArray(data?.files) && data.files.length > 0;
    navigator.share = async data => {
      const answer = window.shareAnswer;
      window.shareAnswer = null;
      if (answer) throw new DOMException('The share sheet stand-in said no', answer);
      window.shared.push({ names: data.files.map(file => file.name), type: data.files[0].type, size: data.files[0].size, others: Object.keys(data).filter(key => key !== 'files') });
    };
  });
  const sharer = await context.newPage();
  sharer.problems = [];
  sharer.on('console', message => { if (['error', 'warning'].includes(message.type())) sharer.problems.push(`${message.type()}: ${message.text()}`); });
  sharer.on('pageerror', error => sharer.problems.push(`pageerror: ${error.message}`));
  await sharer.goto('/');
  await sharer.waitForSelector('#connection[data-state="online"]');
  currentPage = sharer;
  return sharer;
}

/** The main test page shows the same files; let it finish loading a photo before another page uses it up. */
const mainPageHasPhoto = () => page.waitForFunction(() => document.querySelector('.file-preview')?.naturalWidth > 0);

let sharer;
await step('nothing from the PC means nothing extra on the phone; a photo has Copy and Share, nothing to download', async () => {
  assert.ok(await page.locator('#incoming').isHidden(), 'no From Your PC section until the PC sends something');
  sharer = await sharingPhone();
  const photo = sample('white-desk.jpg');
  await pc(`file ${photo}`);
  const card = sharer.locator('.file-card');
  await card.waitFor();
  assert.equal(await card.locator('.clip-kind').innerText(), 'PHOTO');
  assert.equal(await card.locator('.file-name').innerText(), 'white-desk.jpg');
  await sharer.waitForFunction(() => document.querySelector('.file-preview')?.naturalWidth > 0);
  assert.match(await card.locator('.file-preview').getAttribute('src'), /^blob:/, 'one fetch serves the preview, Copy and Share');
  assert.deepEqual(await card.locator('.clip-actions .btn').allInnerTexts(), ['Copy', 'Share']);
  assert.equal(await card.locator('.file-save').count(), 0, 'nothing to download');
  assert.equal(await card.locator('.photo-how').count(), 0, 'no touch-and-hold instructions needed');
  assert.ok(await card.locator('.clip-dismiss').isVisible());
  await sharer.waitForFunction(() => document.querySelector('#clipAnnounce').textContent === 'New photo from your PC');
  assert.deepEqual(await overflowing(sharer), []);
  await shot(sharer, '02f-photo-from-pc');
  assert.equal((await clipsOnPc()).files.length, 1, 'fetching it for Copy and Share does not use it up');
});

await step('Copy puts the photo itself on the clipboard, then it goes away on both sides', async () => {
  await mainPageHasPhoto();
  const card = sharer.locator('.file-card');
  const original = await sharer.evaluate(() => { const image = document.querySelector('.file-preview'); return { width: image.naturalWidth, height: image.naturalHeight }; });
  await card.locator('.file-copy').click();
  await sharer.waitForSelector('.file-copy.done');
  assert.match(await card.locator('.file-copy').innerText(), /Copied/);
  await sharer.waitForSelector('#incoming', { state: 'hidden' });
  const copied = await sharer.evaluate(async () => {
    const [item] = await navigator.clipboard.read();
    const bitmap = await createImageBitmap(await item.getType('image/png'));
    return { types: item.types, width: bitmap.width, height: bitmap.height };
  });
  assert.deepEqual(copied, { types: ['image/png'], ...original }, 'the whole photo, full size');
  const state = await clipsOnPc();
  assert.deepEqual(state.files, []);
  assert.deepEqual([state.done.at(-1).how, state.done.at(-1).by], ['copied', 'phone']);
  await page.waitForSelector('#incoming', { state: 'hidden' });
});

await step('Share hands the real file to the share sheet; closing the sheet keeps it, sharing uses it up', async () => {
  const photo = sample('white-desk.jpg');
  await pc(`file ${photo}`);
  const card = sharer.locator('.file-card');
  await card.waitFor();
  await sharer.waitForFunction(() => document.querySelector('.file-preview')?.naturalWidth > 0);
  await mainPageHasPhoto();

  await sharer.evaluate(() => { window.shareAnswer = 'AbortError'; });
  await card.locator('.file-share').click();
  await sharer.waitForFunction(() => window.shareAnswer === null);
  await sharer.waitForTimeout(300);
  assert.ok(await card.isVisible(), 'closing the share sheet keeps the photo here');
  assert.equal(await card.locator('.clip-note').innerText(), '');
  assert.equal((await clipsOnPc()).files.length, 1);

  await card.locator('.file-share').click();
  await sharer.waitForSelector('.file-share.done');
  assert.deepEqual(await sharer.evaluate(() => window.shared), [{ names: ['white-desk.jpg'], type: 'image/jpeg', size: fs.statSync(photo).size, others: [] }]);
  await sharer.waitForSelector('#incoming', { state: 'hidden' });
  const state = await clipsOnPc();
  assert.deepEqual(state.files, []);
  assert.deepEqual([state.done.at(-1).how, state.done.at(-1).by], ['shared', 'phone']);
  await page.waitForSelector('#incoming', { state: 'hidden' });
});

await step('any file: Share only; a big one is fetched on the tap, and a tap that ran out asks for one more', async () => {
  const folder = fs.mkdtempSync(path.join(os.tmpdir(), 'Taildrop-pc-'));
  const notes = path.join(folder, 'Meeting notes.pdf');
  fs.writeFileSync(notes, '%PDF-1.4 not really');
  await pc(`file ${notes}`);
  const card = sharer.locator('.file-card');
  await card.waitFor();
  assert.equal(await card.locator('.clip-kind').innerText(), 'FILE');
  assert.equal(await card.locator('.file-tile').innerText(), 'PDF');
  assert.deepEqual(await card.locator('.clip-actions .btn').allInnerTexts(), ['Share']);
  assert.equal(await card.locator('.file-tip').count(), 0);
  await shot(sharer, '02g-file-from-pc');

  // Safari only shares inside a tap; if fetching outlasted it, the file is ready and the next tap shares at once.
  await sharer.evaluate(() => { window.shareAnswer = 'NotAllowedError'; });
  await card.locator('.file-share').click();
  await sharer.waitForFunction(() => document.querySelector('.file-card .clip-note')?.textContent === 'Ready. Tap Share again.');
  await card.locator('.file-share').click();
  await sharer.waitForSelector('#incoming', { state: 'hidden' });
  assert.deepEqual(await sharer.evaluate(() => window.shared.at(-1)), { names: ['Meeting notes.pdf'], type: 'application/pdf', size: fs.statSync(notes).size, others: [] });

  const movie = path.join(folder, 'Holiday.mov');
  fs.closeSync(fs.openSync(movie, 'w'));
  fs.truncateSync(movie, 70 * 1024 * 1024); // bigger than what's fetched ahead of time
  await pc(`file ${movie}`);
  await card.waitFor();
  assert.equal(await card.locator('.clip-kind').innerText(), 'VIDEO');
  await card.locator('.file-share').click();
  await sharer.waitForSelector('#incoming', { state: 'hidden', timeout: 30000 });
  assert.deepEqual(await sharer.evaluate(() => window.shared.at(-1)), { names: ['Holiday.mov'], type: 'video/quicktime', size: 70 * 1024 * 1024, others: [] });
  assert.equal((await clipsOnPc()).done.at(-1).how, 'shared');
  assert.deepEqual(sharer.problems, []);
  await sharer.context().close();
  currentPage = page;
  fs.rmSync(folder, { recursive: true, force: true });
});

await step('plain http (HTTPS off in Tailscale): a photo is copied with touch and hold, then Done; files get Download', async () => {
  const context = await browser.newContext({ ...phone, baseURL: BASE });
  await context.addInitScript(() => Object.defineProperty(window, 'isSecureContext', { get: () => false }));
  const plain = await context.newPage();
  currentPage = plain;
  await plain.goto('/');
  const photo = sample('white-desk.jpg');
  await pc(`file ${photo}`);
  const card = plain.locator('.file-card');
  await card.waitFor();
  await plain.waitForFunction(() => document.querySelector('.file-preview')?.naturalWidth > 0);
  await mainPageHasPhoto();
  assert.match(await card.locator('.photo-how').innerText(), /Touch and hold the photo, then tap Copy or Share/);
  assert.deepEqual(await card.locator('.clip-actions .btn').allInnerTexts(), ['Download', 'Done']);
  assert.ok(await card.locator('.clip-dismiss').isHidden(), 'Done replaces the dismiss button on a photo');
  await shot(plain, '02h-photo-from-pc-plain-http');

  // The phone's own touch-and-hold menu does the copying, so nothing may get in its way.
  const menu = await plain.evaluate(async () => {
    const image = document.querySelector('.file-preview');
    const css = (await (await fetch('/styles.css')).text()).replace(/\/\*[\s\S]*?\*\//g, '');
    const blockers = [...css.matchAll(/([^{}]+)\{[^}]*touch-callout:\s*none/g)].map(match => match[1].trim())
      .filter(selector => { for (let el = image; el; el = el.parentElement) if (el.matches(selector)) return true; return false; });
    return { blockers, inLink: !!image.closest('a'), pointer: getComputedStyle(image).pointerEvents };
  });
  assert.deepEqual(menu, { blockers: [], inLink: false, pointer: 'auto' });

  await card.locator('.file-done').click();
  await plain.waitForSelector('#incoming', { state: 'hidden' });
  let state = await clipsOnPc();
  assert.deepEqual(state.files, []);
  assert.deepEqual([state.done.at(-1).how, state.done.at(-1).by], ['done', 'phone']);
  await page.waitForSelector('#incoming', { state: 'hidden' });

  // Download still saves a photo, once.
  await pc(`file ${photo}`);
  await card.waitFor();
  await plain.waitForFunction(() => document.querySelector('.file-preview')?.naturalWidth > 0);
  await mainPageHasPhoto();
  const [download] = await Promise.all([plain.waitForEvent('download'), card.locator('.file-save').click()]);
  assert.equal(download.suggestedFilename(), 'white-desk.jpg');
  assert.equal(fs.statSync(await download.path()).size, fs.statSync(photo).size);
  await plain.waitForSelector('.file-save.done');
  assert.equal(await card.locator('.file-done').count(), 0, 'Done goes once it is downloaded');
  await plain.waitForSelector('#incoming', { state: 'hidden', timeout: 6000 });
  state = await clipsOnPc();
  assert.deepEqual(state.files, []);
  assert.deepEqual([state.done.at(-1).how, state.done.at(-1).by], ['downloaded', 'phone']);
  assert.ok(fs.existsSync(photo), 'the PC keeps its own file');
  await page.waitForSelector('#incoming', { state: 'hidden' });

  // Other files: Download, and a word on how to get Share.
  const notes = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'Taildrop-pc-')), 'Meeting notes.pdf');
  fs.writeFileSync(notes, '%PDF-1.4 not really');
  await pc(`file ${notes}`);
  await card.waitFor();
  assert.deepEqual(await card.locator('.clip-actions .btn').allInnerTexts(), ['Download']);
  assert.match(await card.locator('.file-tip').innerText(), /HTTPS in Tailscale/);
  await card.locator('.clip-dismiss').click();
  await plain.waitForSelector('#incoming', { state: 'hidden' });
  await page.waitForSelector('#incoming', { state: 'hidden' });
  await context.close();
  currentPage = page;
});

await step('any file: dismissed on the phone, or taken back by the PC, it goes away on both sides', async () => {
  const notes = path.join(fs.mkdtempSync(path.join(os.tmpdir(), 'Taildrop-pc-')), 'Meeting notes.pdf');
  fs.writeFileSync(notes, '%PDF-1.4 not really');
  await pc(`file ${notes}`);
  const card = page.locator('.file-card');
  await card.waitFor();
  assert.equal(await card.locator('.clip-kind').innerText(), 'FILE');
  assert.equal(await card.locator('.file-tile').innerText(), 'PDF');
  assert.equal(await card.locator('.file-preview').count(), 0);
  await shot(page, '02i-file-from-pc-no-share');
  await card.locator('.clip-dismiss').click();
  await page.waitForSelector('#incoming', { state: 'hidden' });
  assert.deepEqual((await clipsOnPc()).files, []);

  await pc(`file ${notes}`);
  await page.locator('.file-card').waitFor();
  await pc('unfile');
  await page.waitForSelector('#incoming', { state: 'hidden' });
});

console.log('\nScan Document');
await step('photo → page found, flattened and saved to the PC; nothing about it is stored on the phone', async () => {
  await page.setInputFiles('#camera', sample('a4-tilted.jpg'));
  await page.waitForSelector('#view-result:not([hidden])', { timeout: 30000 });
  await page.waitForFunction(() => document.querySelector('#resultImage').naturalWidth > 0);
  assert.equal(scans().length, 1);
  assert.equal(await page.locator('#resultTitle').innerText(), 'Scan 1');
  assert.equal(await page.locator('#resultStatus').innerText(), '✓ Saved to your PC'.replace('✓ ', ''));
  assert.match(scans()[0], /^Scan \d{4}-\d{2}-\d{2} at \d{2}\.\d{2}\.\d{2}\.jpg$/);
  assert.ok(await visible(page, '#adjust') && await visible(page, '#rotate') && await visible(page, '#nextPage'));
  const dims = await page.evaluate(() => ({ w: document.querySelector('#resultImage').naturalWidth, h: document.querySelector('#resultImage').naturalHeight }));
  assert.ok(Math.abs(dims.w / dims.h - 210 / 297) < 0.03, `preview aspect ${dims.w}x${dims.h}`);
  await shot(page, '03-scan-result-light');
  // no cached copies of private scan images
  const headers = await (await page.request.get(await page.locator('#resultImage').getAttribute('src'))).headers();
  assert.match(headers['cache-control'], /no-store/);
});

await step('look: Black & White replaces the same file on the PC', async () => {
  const [name] = scans();
  const before = sizeOf(name);
  await page.click('[data-filter="bw"]');
  await page.waitForFunction(() => document.querySelector('[data-filter="bw"]').getAttribute('aria-checked') === 'true');
  await page.waitForFunction(() => document.querySelector('#resultBusy').hidden);
  assert.deepEqual(scans(), [name]);
  assert.notEqual(sizeOf(name), before);
  await shot(page, '04-scan-bw');
  // a radio group: only the ticked look is a tab stop, and arrow keys move the tick (and keep focus on it)
  assert.deepEqual(await page.$$eval('.segmented [data-filter]', buttons => buttons.map(b => b.tabIndex)), [-1, -1, 0, -1]);
  await page.focus('[data-filter="bw"]');
  await page.keyboard.press('ArrowLeft');
  await page.waitForFunction(() => document.querySelector('[data-filter="gray"]').getAttribute('aria-checked') === 'true');
  assert.equal(await page.evaluate(() => document.activeElement.dataset.filter), 'gray');
  await page.waitForFunction(() => document.querySelector('#resultBusy').hidden);
  await page.click('[data-filter="auto"]');
  await page.waitForFunction(() => document.querySelector('[data-filter="auto"]').getAttribute('aria-checked') === 'true');
  await page.waitForFunction(() => document.querySelector('#resultBusy').hidden);
});

await step('rotate turns the page a quarter turn', async () => {
  const before = await page.evaluate(() => [document.querySelector('#resultImage').naturalWidth, document.querySelector('#resultImage').naturalHeight]);
  await page.click('#rotate');
  await page.waitForFunction(w => document.querySelector('#resultImage').naturalHeight === w && document.querySelector('#resultBusy').hidden, before[0]);
  const after = await page.evaluate(() => [document.querySelector('#resultImage').naturalWidth, document.querySelector('#resultImage').naturalHeight]);
  assert.ok(Math.abs(after[0] - before[1]) <= 1 && Math.abs(after[1] - before[0]) <= 1);
  await page.click('#rotate'); await page.click('#rotate'); await page.click('#rotate'); // back upright
  await page.waitForFunction(w => document.querySelector('#resultImage').naturalWidth === w && document.querySelector('#resultBusy').hidden, before[0], { timeout: 30000 });
});

await step('adjust edges: handles can be dragged and the PC re-renders the same file', async () => {
  const [name] = scans();
  const before = sizeOf(name);
  await page.click('#adjust');
  await page.waitForSelector('#view-adjust:not([hidden])');
  await page.waitForFunction(() => document.querySelectorAll('#overlay g[role="slider"]').length === 8);
  await shot(page, '05-adjust-light');
  assert.ok(await page.locator('#adjustDone').isEnabled());

  const rect = await page.locator('#overlay').boundingBox();
  const photo = await page.locator('#photoWrap').boundingBox();
  assert.ok(rect.width <= photo.width + 1 && rect.height <= photo.height + 1, 'overlay sits exactly on the photo');

  // drag the top-left corner inwards and bend the left edge
  await dragHandle(page, 'Move top left corner', 40, 60);
  await dragHandle(page, 'Bend left edge', -25, 0);
  await page.click('#adjustDone');
  await page.waitForSelector('#view-result:not([hidden])');
  await page.waitForFunction(() => document.querySelector('#resultBusy').hidden);
  assert.deepEqual(scans(), [name]);
  assert.notEqual(sizeOf(name), before);
});

await step('adjust: Reset and Straight Edges work; Cancel leaves the scan alone', async () => {
  const [name] = scans();
  const before = sizeOf(name);
  await page.click('#adjust');
  await page.waitForFunction(() => document.querySelectorAll('#overlay g[role="slider"]').length === 8);
  const path1 = await page.locator('#overlay .outline').getAttribute('d');
  await page.click('#straightenEdges');
  const path2 = await page.locator('#overlay .outline').getAttribute('d');
  assert.notEqual(path1, path2);
  await page.click('#resetEdges');
  assert.equal(await page.locator('#overlay .outline').getAttribute('d'), path1);
  await page.click('#adjustCancel');
  await page.waitForSelector('#view-result:not([hidden])');
  assert.equal(sizeOf(name), before);
});

await step('scan next page → Scan 2, then Done leaves both in the list with thumbnails', async () => {
  await page.click('#nextPage'); // opens the camera (a click on the hidden input); the test then supplies the photo
  await page.setInputFiles('#camera', sample('receipt-curled.jpg'));
  await page.waitForFunction(() => document.querySelector('#resultTitle').textContent === 'Scan 2', null, { timeout: 30000 });
  await page.waitForFunction(() => document.querySelector('#resultImage').naturalWidth > 0);
  assert.equal(scans().length, 2);
  const dims = await page.evaluate(() => ({ w: document.querySelector('#resultImage').naturalWidth, h: document.querySelector('#resultImage').naturalHeight }));
  assert.ok(dims.h / dims.w > 2.4, `a receipt is tall and narrow: ${dims.w}x${dims.h}`);
  await shot(page, '06-receipt-result');
  await page.click('#done');
  await page.waitForSelector('#sheet', { state: 'hidden' });
  await page.waitForFunction(() => [...document.querySelectorAll('#queue .thumb img')].filter(img => img.naturalWidth > 0).length >= 2);
  await shot(page, '07-home-with-scans');
});

await step('tapping a finished scan reopens it', async () => {
  await page.locator('#queue .row[data-openable]').first().click();
  await page.waitForSelector('#view-result:not([hidden])');
  await page.waitForFunction(() => document.querySelector('#resultImage').naturalWidth > 0);
  assert.match(await page.locator('#resultTitle').innerText(), /Scan [12]/);
});

await step('retake removes the old page from the PC and takes its place', async () => {
  // Compare by content, not name: a retake within the same second legitimately reuses the freed file name.
  const fingerprint = () => new Set(scans().map(name => crypto.createHash('sha1').update(fs.readFileSync(path.join(INBOX, name))).digest('hex')));
  const before = fingerprint();
  const count = scans().length;
  const title = await page.locator('#resultTitle').innerText();
  await page.click('#retake');
  await page.waitForSelector('#view-wait:not([hidden])');
  await shot(page, '08-retake-wait');
  await page.setInputFiles('#camera', sample('a4-tilted.jpg'));
  await page.waitForSelector('#view-result:not([hidden])', { timeout: 30000 });
  await page.waitForFunction(t => document.querySelector('#resultTitle').textContent === t, title);
  await page.waitForFunction(() => document.querySelector('#resultBusy').hidden);
  const after = fingerprint();
  assert.equal(scans().length, count, 'same number of scans');
  assert.equal([...after].filter(hash => !before.has(hash)).length, 1, 'exactly one new page');
  assert.equal([...before].filter(hash => !after.has(hash)).length, 1, 'exactly one old page gone');
  await page.click('#done');
});

console.log('\nScan to PDF');
const resultReady = (page, title) => page.waitForFunction(t => document.querySelector('#resultTitle').textContent === t
  && !document.querySelector('#view-result').hidden && document.querySelector('#resultBusy').hidden
  && document.querySelector('#resultImage').naturalWidth > 0, title, { timeout: 30000 });

await step('first page starts one PDF on the PC, no JPEG', async () => {
  const jpegs = scans().length;
  assert.equal(await page.locator('#scanPdf strong').innerText(), 'Scan to PDF');
  await page.click('#scanPdf');
  await page.setInputFiles('#camera', sample('a4-tilted.jpg'));
  await resultReady(page, 'Page 1 of 1');
  assert.equal(scans().length, jpegs);
  assert.equal(pdfs().length, 1);
  assert.match(pdfs()[0], /^Scan \d{4}-\d{2}-\d{2} at \d{2}\.\d{2}\.\d{2}\.pdf$/);
  assert.deepEqual(pdfPages(pdfs()[0]), { count: 1, sizes: ['595.28x841.89'], bits: [8] }); // A4, like the paper
  assert.equal(await page.locator('#resultStatus').innerText(), 'Saved to your PC · 1-page PDF');
  assert.ok(await page.locator('#pager').isHidden());
  await shot(page, '18-pdf-page-1');
});

await step('Scan Next Page adds page 2 to the same PDF; pages can be flipped through', async () => {
  await page.click('#nextPage');
  await page.setInputFiles('#camera', sample('receipt-curled.jpg'));
  await resultReady(page, 'Page 2 of 2');
  assert.equal(pdfs().length, 1);
  assert.equal(pdfPages(pdfs()[0]).count, 2);
  assert.equal(await page.locator('#resultStatus').innerText(), 'Saved to your PC · 2-page PDF');
  assert.ok(await visible(page, '#pager'));
  assert.equal(await page.locator('#pagePrev').innerText(), 'Page 1');
  assert.ok(await page.locator('#pageNext').isDisabled());
  await shot(page, '19-pdf-page-2');
  await page.click('#pagePrev');
  await resultReady(page, 'Page 1 of 2');
  assert.ok(await page.locator('#pagePrev').isDisabled());
  assert.equal(await page.locator('#pageNext').innerText(), 'Page 2');
});

await step('look and rotation change just that page of the PDF', async () => {
  const [name] = pdfs();
  await page.click('[data-filter="bw"]');
  await page.waitForFunction(() => document.querySelector('[data-filter="bw"]').getAttribute('aria-checked') === 'true' && document.querySelector('#resultBusy').hidden);
  await page.click('#rotate');
  await page.waitForFunction(() => { const img = document.querySelector('#resultImage'); return img.naturalWidth > img.naturalHeight && document.querySelector('#resultBusy').hidden; });
  const after = pdfPages(name);
  assert.equal(after.count, 2);
  assert.equal(after.sizes[0], '841.89x595.28', 'page 1 turned to landscape A4');
  assert.deepEqual(after.bits, [1, 8], 'page 1 is 1-bit black & white, page 2 untouched');
  await page.click('[data-filter="auto"]');
  await page.waitForFunction(() => document.querySelector('[data-filter="auto"]').getAttribute('aria-checked') === 'true' && document.querySelector('#resultBusy').hidden);
  for (let i = 0; i < 3; i++) {
    await page.click('#rotate');
    await page.waitForFunction(() => document.querySelector('#resultBusy').hidden && !document.querySelector('#rotate').disabled);
  }
  await page.waitForFunction(() => { const img = document.querySelector('#resultImage'); return img.naturalWidth < img.naturalHeight; });
  assert.equal(pdfPages(name).sizes[0], '595.28x841.89');
});

await step('retaking page 1 replaces it in place', async () => {
  const [name] = pdfs();
  const before = fs.readFileSync(path.join(INBOX, name));
  await page.click('#retake');
  await page.waitForSelector('#view-wait:not([hidden])');
  assert.equal(await page.locator('#waitTitle').innerText(), 'Ready for the new page');
  await page.setInputFiles('#camera', sample('white-desk.jpg'));
  await resultReady(page, 'Page 1 of 2');
  assert.deepEqual(pdfs(), [name]);
  assert.equal(pdfPages(name).count, 2);
  assert.notDeepEqual(fs.readFileSync(path.join(INBOX, name)), before);
  // the receipt is still page 2: tall and narrow, fitted to Letter height
  assert.match(pdfPages(name).sizes[1], /^\d+(\.\d+)?x792$/);
});

await step('Done: one row for the whole PDF; tapping it lets you add more pages', async () => {
  await page.click('#done');
  await page.waitForSelector('#sheet', { state: 'hidden' });
  const row = page.locator('#queue .row', { has: page.locator('.thumb[data-badge="PDF"]') });
  assert.equal(await row.count(), 1);
  assert.equal(await row.locator('.status').innerText(), 'Sent · 2-page PDF · tap to edit');
  assert.equal(await row.locator('.name').innerText(), pdfs()[0].replace(/\.pdf$/, ''));
  await page.waitForFunction(() => document.querySelector('#queue .thumb[data-badge="PDF"] img')?.naturalWidth > 0);
  await shot(page, '20-home-with-pdf');

  await row.click();
  await page.waitForSelector('#view-result:not([hidden])');
  assert.match(await page.locator('#resultTitle').innerText(), /^Page [12] of 2$/);
  await page.click('#nextPage');
  await page.setInputFiles('#camera', sample('a4-tilted.jpg'));
  await resultReady(page, 'Page 3 of 3');
  assert.equal(pdfs().length, 1);
  assert.equal(pdfPages(pdfs()[0]).count, 3);
  await page.click('#done');
  await page.waitForSelector('#sheet', { state: 'hidden' });
  assert.equal(await row.locator('.status').innerText(), 'Sent · 3-page PDF · tap to edit');
});

await step('Scan Document afterwards is back to one JPEG per page', async () => {
  const jpegs = scans().length;
  await page.click('#scan');
  await page.setInputFiles('#camera', sample('a4-tilted.jpg'));
  await page.waitForSelector('#view-result:not([hidden])', { timeout: 30000 });
  await page.waitForFunction(() => /^Scan \d+$/.test(document.querySelector('#resultTitle').textContent));
  assert.equal(scans().length, jpegs + 1);
  assert.equal(pdfPages(pdfs()[0]).count, 3);
  assert.ok(await page.locator('#pager').isHidden());
  await page.click('#done');
});

console.log('\nShare to Taildrop from other apps');
await step('setup guide shows this PC\'s share address, and that address takes files the way the Shortcut sends them', async () => {
  await page.click('#shareSetup');
  await page.waitForSelector('#shareSheet:not([hidden])');
  assert.notEqual(await page.locator('#app').getAttribute('inert'), null);
  const url = await page.locator('#shareUrl').inputValue();
  assert.equal(url, `${BASE}/api/share`);
  assert.equal(await page.locator('#shareSheet .steps > li').count(), 5);
  assert.equal(await page.locator('#shareSheet .step-action').getAttribute('href'), 'shortcuts://create-shortcut');
  assert.deepEqual(await overflowing(page), []);
  const small = await page.$$eval('#shareSheet button, #shareSheet a', controls => controls
    .map(control => ({ text: control.textContent.trim(), h: control.getBoundingClientRect().height, w: control.getBoundingClientRect().width }))
    .filter(control => control.h < 44 || control.w < 44));
  assert.deepEqual(small, []);
  await page.click('#copyShareUrl');
  await page.waitForFunction(() => /^(Copied|Selected)$/.test(document.querySelector('#copyShareUrl').textContent));
  await shot(page, '22-share-setup');

  // What the Shortcut does with a shared file: a form post with the X-Taildrop header.
  const response = await page.request.post(url, {
    headers: { 'X-Taildrop': '1' },
    multipart: { file: { name: 'Shared from Files.txt', mimeType: 'text/plain', buffer: Buffer.from('from the share sheet') } }
  });
  assert.equal(response.status(), 201);
  assert.ok(inbox().includes('Shared from Files.txt'));
  const refused = await page.request.post(url, { multipart: { file: { name: 'sneaky.txt', mimeType: 'text/plain', buffer: Buffer.from('x') } } });
  assert.equal(refused.status(), 400, 'no X-Taildrop header, no file');
  assert.ok(!inbox().includes('sneaky.txt'));

  await page.click('#shareDone');
  await page.waitForSelector('#shareSheet', { state: 'hidden' });
  assert.equal(await page.locator('#app').getAttribute('inert'), null);
});

console.log('\nWhen detection is unsure');
await step('opens the edge editor straight away, with a clear instruction', async () => {
  await page.setInputFiles('#camera', sample('no-page.jpg'));
  await page.waitForSelector('#view-adjust:not([hidden])', { timeout: 30000 });
  await page.waitForFunction(() => document.querySelectorAll('#overlay g[role="slider"]').length === 8);
  assert.match(await page.locator('#adjustHint').innerText(), /couldn’t find the page edges for sure/);
  await shot(page, '09-adjust-unsure');
  await page.click('#adjustCancel');
  await page.waitForSelector('#view-result:not([hidden])');
  await page.click('#done');
});

console.log('\nProblems');
await step('an unreadable photo explains itself and offers to send it as-is', async () => {
  const sentBefore = await page.locator('#queue .row[data-state="sent"]').count();
  await page.setInputFiles('#camera', sample('not-a-photo.jpg'));
  await page.waitForSelector('#busyActions:not([hidden])', { timeout: 30000 });
  assert.match(await page.locator('#busyText').innerText(), /doesn.t look like a photo/);
  assert.ok(await visible(page, '#busyRetry') && await visible(page, '#busyAsIs'));
  await shot(page, '10-scan-error');
  await page.click('#busyAsIs');
  await page.waitForSelector('#sheet', { state: 'hidden' });
  await waitForSent(page, sentBefore + 1);
  assert.ok(inbox().includes('not-a-photo.jpg'));
  assert.equal(await page.locator('#queue .row[data-state="failed"]').count(), 0, 'the failed scan attempt leaves no stray row');
});

await step('losing the PC shows a banner; coming back clears it', async () => {
  await page.context().setOffline(true);
  await page.waitForSelector('#connection[data-state="offline"]', { timeout: 20000 });
  assert.ok(await visible(page, '#banner'));
  await shot(page, '11-offline');
  await page.context().setOffline(false);
  await page.click('#connection');
  await page.waitForSelector('#connection[data-state="online"]', { timeout: 20000 });
  assert.ok(await page.locator('#banner').isHidden());
});

await step('no console errors or CSP violations', async () => {
  assert.deepEqual(page.problems.filter(problem => !/Failed to load resource.*(415|400)/.test(problem)), []);
});

console.log('\nAppearance');
await step('dark mode and very large text still fit', async () => {
  const dark = await newPage('dark');
  await shot(dark, '12-home-dark');
  await pc('send https://www.example.com/recipes/sourdough?servings=2');
  await dark.waitForSelector('.clip-card');
  await dark.fill('#clipText', 'Sent from the phone');
  await dark.click('#clipSend');
  await dark.waitForSelector('#outgoing .clip-row');
  await shot(dark, '12b-clips-dark');
  await dark.click('.clip-dismiss');
  await dark.click('#outgoing .btn');
  await dark.waitForSelector('#incoming', { state: 'hidden' });
  await dark.setInputFiles('#camera', sample('a4-tilted.jpg'));
  await dark.waitForSelector('#view-result:not([hidden])', { timeout: 30000 });
  await dark.waitForFunction(() => document.querySelector('#resultImage').naturalWidth > 0);
  await shot(dark, '13-result-dark');
  await dark.click('#adjust');
  await dark.waitForFunction(() => document.querySelectorAll('#overlay g[role="slider"]').length === 8);
  await shot(dark, '14-adjust-dark');
  await dark.click('#adjustCancel');
  await dark.click('#done');

  // Accessibility text size (Dynamic Type "Larger Accessibility Sizes" is roughly 1.6x).
  await dark.evaluate(() => document.documentElement.style.setProperty('font-size', '27px', 'important'));
  await shot(dark, '15-home-large-text');
  assert.deepEqual(await overflowing(dark), [], 'nothing runs off the screen at large text');
  await dark.click('#shareSetup');
  await dark.waitForSelector('#shareSheet:not([hidden])');
  await shot(dark, '23-share-setup-dark-large-text');
  assert.deepEqual(await overflowing(dark), [], 'the share setup fits at large text');
  const [title, done] = await Promise.all(['#shareTitle', '#shareDone'].map(selector => dark.locator(selector).boundingBox()));
  assert.ok(title.x + title.width <= done.x + 1, `the title stays clear of Done at large text (title ends at ${title.x + title.width}, Done starts at ${done.x})`);
  await dark.keyboard.press('Escape');
  await dark.waitForSelector('#shareSheet', { state: 'hidden' });
  await dark.click('#library'); // just to exercise the button; the file picker is not shown in headless mode
  assert.deepEqual(dark.problems.filter(problem => !/Failed to load resource/.test(problem)), []);
});

await step('landscape iPhone', async () => {
  const context = await browser.newContext({ ...phone, viewport: { width: 844, height: 390 }, screen: { width: 844, height: 390 }, baseURL: BASE });
  const landscape = await context.newPage();
  currentPage = landscape;
  await landscape.goto('/');
  await landscape.waitForSelector('#connection[data-state="online"]');
  await shot(landscape, '16-home-landscape');
  assert.deepEqual(await overflowing(landscape), []);
  await landscape.setInputFiles('#camera', sample('a4-tilted.jpg'));
  await landscape.waitForSelector('#view-result:not([hidden])', { timeout: 30000 });
  await landscape.waitForFunction(() => document.querySelector('#resultImage').naturalWidth > 0);
  await shot(landscape, '17-result-landscape');
  const preview = await landscape.locator('#resultImage').boundingBox();
  assert.ok(preview.height > 250, `page preview is big enough to read in landscape (${Math.round(preview.height)}px tall)`);
  // every control reachable without scrolling the sheet
  for (const selector of ['#nextPage', '#done', '#retake', '#adjust']) {
    const box = await landscape.locator(selector).boundingBox();
    assert.ok(box && box.y >= 0 && box.y + box.height <= 390, `${selector} on screen in landscape`);
  }
  await landscape.click('#done');

  // A PDF adds a row of page buttons; everything still fits.
  await landscape.click('#scanPdf');
  await landscape.setInputFiles('#camera', sample('a4-tilted.jpg'));
  await resultReady(landscape, 'Page 1 of 1');
  await landscape.click('#nextPage');
  await landscape.setInputFiles('#camera', sample('a4-tilted.jpg'));
  await resultReady(landscape, 'Page 2 of 2');
  await shot(landscape, '21-pdf-landscape');
  for (const selector of ['#nextPage', '#done', '#retake', '#adjust', '#pagePrev', '#pageNext']) {
    const box = await landscape.locator(selector).boundingBox();
    assert.ok(box && box.y >= 0 && box.y + box.height <= 390, `${selector} on screen in landscape`);
  }
});

// ---------- live camera ----------
// Chromium's fake camera plays samples/live-camera.mjpeg (written by the SamplePhotos test): a page held still,
// close-ups sweeping over it, the same page again, then the next page. http://127.0.0.1 counts as a secure page,
// so the live scanner runs here exactly as on the phone over HTTPS.

const cameraVideo = sample('live-camera.mjpeg');
let liveBrowser = null;
if (fs.existsSync(cameraVideo)) {
  console.log('\nLive camera');
  liveBrowser = await chromium.launch({
    executablePath,
    args: ['--no-sandbox', '--use-fake-ui-for-media-stream', '--use-fake-device-for-media-stream', `--use-file-for-fake-video-capture=${cameraVideo}`]
  });
  const context = await liveBrowser.newContext({ ...phone, baseURL: BASE, permissions: ['camera'] });
  const live = await context.newPage();
  live.problems = [];
  live.on('console', message => { if (['error', 'warning'].includes(message.type())) live.problems.push(`${message.type()}: ${message.text()}`); });
  live.on('pageerror', error => live.problems.push(`pageerror: ${error.message}`));
  await live.goto('/');
  await live.waitForSelector('#connection[data-state="online"]');
  currentPage = live;
  const liveState = () => live.evaluate(() => document.querySelector('#view-live').dataset.state);
  const before = scans().length;

  await step('Scan Document opens the live camera; the page outline follows the paper and it is taken once still', async () => {
    assert.match(await live.locator('#scanHint').innerText(), /Live camera/);
    await live.click('#scan');
    await live.waitForSelector('#view-live:not([hidden])');
    await live.waitForFunction(() => document.querySelector('#liveVideo').videoWidth > 0);
    await live.waitForSelector('#livePage.shown', { timeout: 15000 });
    await shot(live, '20-live-aim');
    await live.waitForFunction(() => ['taking', 'detail'].includes(document.querySelector('#view-live').dataset.state), null, { timeout: 15000 });
    assert.deepEqual(await overflowing(live), []);
  });

  await step('close-ups add detail until the page is sharp, then it is saved to the PC and shown', async () => {
    await live.waitForSelector('#liveDetail:not([hidden])', { timeout: 20000 });
    const first = parseInt(await live.locator('#detailPercent').innerText(), 10);
    await live.waitForFunction(start => parseInt(document.querySelector('#detailPercent').textContent, 10) > start + 10, first, { timeout: 30000 });
    await shot(live, '21-live-detail');
    await live.waitForSelector('#liveReview:not([hidden])', { timeout: 90000 });
    await live.waitForFunction(() => document.querySelector('#liveReviewImage').naturalWidth > 0 && document.querySelector('#liveReviewBusy').hidden);
    await shot(live, '22-live-review');
    assert.equal(await live.locator('#liveReviewTitle').innerText(), 'Page 1');
    assert.equal(scans().length, before + 1);
    const dims = await live.evaluate(() => ({ w: document.querySelector('#liveReviewImage').naturalWidth, h: document.querySelector('#liveReviewImage').naturalHeight }));
    assert.ok(Math.abs(dims.w / dims.h - 210 / 297) < 0.03, `page aspect ${dims.w}x${dims.h}`);
    // The camera keeps running under the review, ready for the next page.
    assert.equal(await live.evaluate(() => document.querySelector('#liveVideo').srcObject?.active), true);
  });

  await step('look changes replace the same file on the PC', async () => {
    const name = scans().at(-1);
    const size = sizeOf(name);
    await live.click('[data-live-filter="bw"]');
    await live.waitForFunction(() => document.querySelector('[data-live-filter="bw"]').getAttribute('aria-checked') === 'true' && document.querySelector('#liveReviewBusy').hidden, null, { timeout: 30000 });
    assert.equal(scans().length, before + 1);
    assert.notEqual(sizeOf(name), size);
  });

  await step('Looks Good goes straight back to the camera for the next page', async () => {
    await live.click('#liveApprove');
    assert.ok(await live.locator('#liveReview').isHidden());
    assert.ok(['aim', 'taking', 'detail'].includes(await liveState()));
    assert.equal(await live.locator('#liveCount').innerText(), '1 page');
    assert.ok(await visible(live, '#liveStack'));
    await shot(live, '23-live-next');
  });

  await step('Finish saves a page early; Retake removes it again', async () => {
    await live.waitForSelector('#liveDetail:not([hidden])', { timeout: 60000 });
    await live.click('#liveFinish');
    await live.waitForSelector('#liveReview:not([hidden])', { timeout: 60000 });
    assert.equal(await live.locator('#liveReviewTitle').innerText(), 'Page 2');
    assert.equal(scans().length, before + 2);
    await live.click('#liveRetake');
    await live.waitForFunction(n => document.querySelector('#liveCount').textContent === n, '1 page');
    await waitFor(() => scans().length === before + 1);
  });

  await step('Cancel drops a page in progress; Done closes the camera and lists the page', async () => {
    await live.waitForFunction(() => ['taking', 'detail'].includes(document.querySelector('#view-live').dataset.state), null, { timeout: 60000 });
    assert.equal(await live.locator('#liveClose').innerText(), 'Cancel');
    await live.click('#liveClose');
    assert.equal(await liveState(), 'aim');
    assert.equal(await live.locator('#liveClose').innerText(), 'Done');
    await live.click('#liveClose');
    await live.waitForSelector('#sheet', { state: 'hidden' });
    assert.equal(await live.evaluate(() => document.querySelector('#liveVideo').srcObject), null, 'camera released');
    await shot(live, '24-live-home');
    assert.match(await live.locator('#queue .row .status').first().innerText(), /tap to review/);
    assert.equal(scans().length, before + 1);
    // Reopening a live page: look and rotation, but no edge editor (it was built from many frames).
    await live.locator('#queue .row[data-openable]').first().click();
    await live.waitForSelector('#view-result:not([hidden])');
    assert.ok(await live.locator('#adjust').isHidden());
    assert.ok(await visible(live, '#rotate'));
    await live.click('#done');
  });

  await step('dark mode and landscape', async () => {
    const dark = await liveBrowser.newContext({ ...phone, colorScheme: 'dark', viewport: { width: 844, height: 390 }, screen: { width: 844, height: 390 }, baseURL: BASE, permissions: ['camera'] });
    const page2 = await dark.newPage();
    currentPage = page2;
    await page2.goto('/');
    await page2.waitForSelector('#connection[data-state="online"]');
    await page2.click('#scan');
    await page2.waitForSelector('#liveDetail:not([hidden])', { timeout: 30000 });
    await page2.waitForTimeout(1500);
    await shot(page2, '25-live-detail-landscape-dark');
    assert.deepEqual(await overflowing(page2), []);
    const finish = await page2.locator('#liveFinish').boundingBox();
    assert.ok(finish && finish.y + finish.height <= 390 && finish.x + finish.width <= 844, 'Finish on screen in landscape');
    await page2.click('#liveClose');
    await page2.click('#liveClose');
    await dark.close();
  });

  await step('no console errors on the live camera', async () => {
    assert.deepEqual(live.problems, []);
  });

  await step('camera access refused: says how to allow it, and offers a photo instead', async () => {
    // The full Chromium (not the headless shell) answers a refused prompt the way Safari does: NotAllowedError.
    const denied = await chromium.launch({ ...(executablePath ? { executablePath } : { channel: 'chromium' }), args: ['--no-sandbox', '--use-fake-device-for-media-stream', '--deny-permission-prompts'] });
    const context2 = await denied.newContext({ ...phone, baseURL: BASE });
    const page3 = await context2.newPage();
    currentPage = page3;
    await page3.goto('/');
    await page3.waitForSelector('#connection[data-state="online"]');
    await page3.click('#scan');
    await page3.waitForSelector('#liveProblem:not([hidden])', { timeout: 15000 });
    assert.equal(await page3.locator('#liveProblemTitle').innerText(), 'Camera access is off');
    assert.ok(await visible(page3, '#livePhoto'));
    await shot(page3, '26-live-camera-denied');
    await page3.click('#livePhoto');
    await page3.waitForSelector('#sheet', { state: 'hidden' });
    await denied.close();
  });
} else {
  console.log(`\nLive camera: skipped (no ${cameraVideo}; run the SamplePhotos test to write it)`);
}

async function waitFor(condition, timeout = 10000) {
  const until = Date.now() + timeout;
  while (!condition()) {
    if (Date.now() > until) throw new Error('timed out');
    await new Promise(resolve => setTimeout(resolve, 100));
  }
}

// ---------- done ----------

await liveBrowser?.close();
await browser.close();
host.kill();
const failed = results.filter(result => !result.ok);
console.log(`\n${results.length - failed.length}/${results.length} passed. Screenshots: ${SHOTS}`);
fs.rmSync(INBOX, { recursive: true, force: true });
process.exit(failed.length ? 1 : 0);

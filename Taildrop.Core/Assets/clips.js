// Text and links, both ways, and files from the PC, one time each. Things the PC sends appear as cards at the top of
// the page (only then: with nothing from the PC, there is no card and no section): a big Copy (and Open, for a link)
// for text, a picture preview and Download for a file. Text sent from here waits in a short list until the PC
// copies it. Either way, something disappears from both screens as soon as it is used.
//
// Updates arrive over a long poll (GET /api/clips?after=version), which the PC answers as soon as anything changes.

import { checkConnection, formatBytes, FILE_ICON, PHOTO_ICON } from './transfers.js';

const $ = selector => document.querySelector(selector);
const incoming = $('#incoming');
const incomingList = $('#incomingList');
const incomingCount = $('#incomingCount');
const composer = $('#composer');
const field = $('#clipText');
const sendButton = $('#clipSend');
const pasteButton = $('#clipPaste');
const note = $('#composerNote');
const outgoing = $('#outgoing');
const announcer = $('#clipAnnounce');

const MAX_LENGTH = 100_000;
const COPIED_LINGER_MS = 900;      // "Copied" stays on the card this long before it folds away
const FAREWELL_MS = 2600;          // "Copied on your PC" stays on an outgoing row this long
const DOWNLOADED_LINGER_MS = 1800; // "Downloaded" stays on a file card this long
const MAX_PREVIEW_BYTES = 40 * 1024 * 1024; // the PC previews pictures up to this size
const reducedMotion = window.matchMedia('(prefers-reduced-motion: reduce)');

const LINK_ICON = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M10 14a4.5 4.5 0 0 0 6.4 0l3.2-3.2a4.5 4.5 0 0 0-6.4-6.4L11.8 5.8"/><path d="M14 10a4.5 4.5 0 0 0-6.4 0l-3.2 3.2a4.5 4.5 0 0 0 6.4 6.4l1.4-1.4"/></svg>';
const TEXT_ICON = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M5 6h14M5 10.5h14M5 15h9"/></svg>';
const CLOSE_ICON = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.4" stroke-linecap="round" aria-hidden="true"><path d="M7 7l10 10M17 7 7 17"/></svg>';
const COPY_ICON = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="9" y="9" width="11" height="11" rx="2"/><path d="M5 15V6a2 2 0 0 1 2-2h9"/></svg>';
const CHECK_ICON = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2.6" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m5 12.5 4.5 4.5L19 7.5"/></svg>';

const VIDEO_TYPES = /\.(mp4|mov|m4v|webm|mkv|avi)$/i;
const HOVER_POINTER = matchMedia('(hover: hover) and (pointer: fine)'); // a mouse: right-click instead of touch and hold

/** id -> { clip, el, mine, file } for everything on screen (file: true for a file from the PC). */
const shown = new Map();
/** Clips this page already used up, so a poll that raced the DELETE doesn't bring them back. */
const gone = new Set();
let version = 0;
let loaded = false; // the first answer fills the page silently; later arrivals are announced

/** Tells screen-reader users what changed, without reading out whole cards. */
function announce(message) {
  announcer.textContent = '';
  setTimeout(() => { announcer.textContent = message; }, 50); // a fresh change, so the same words are read again
}

// ---------- clipboard ----------

/**
 * Copies text. Over plain http (how the phone reaches the PC) the async Clipboard API isn't available, so this
 * falls back to selecting a hidden text area and execCommand('copy'), which iOS Safari allows inside a tap.
 * The fallback runs synchronously, so it still counts as part of the tap.
 */
export async function copyText(text) {
  if (window.isSecureContext && navigator.clipboard?.writeText) {
    try { await navigator.clipboard.writeText(text); return true; } catch { /* fall back below */ }
  }
  const buffer = document.createElement('textarea');
  buffer.value = text;
  buffer.setAttribute('readonly', ''); // no keyboard
  buffer.setAttribute('aria-hidden', 'true');
  buffer.className = 'copy-buffer';
  document.body.append(buffer);
  buffer.select();
  buffer.setSelectionRange(0, text.length);
  let copied = false;
  try { copied = document.execCommand('copy'); } catch { copied = false; }
  buffer.remove();
  document.getSelection()?.removeAllRanges();
  return copied;
}

// ---------- talking to the PC ----------

async function call(method, url, body) {
  const response = await fetch(url, {
    method,
    cache: 'no-store',
    keepalive: method === 'DELETE', // finishes even if tapping Open just took us to another page
    headers: { 'X-Taildrop': '1', ...(body ? { 'Content-Type': 'application/json' } : {}) },
    body: body ? JSON.stringify(body) : undefined
  });
  let data = null;
  try { data = await response.json(); } catch { /* not JSON */ }
  if (!response.ok) {
    const error = new Error(data?.error || 'Something went wrong');
    error.status = response.status;
    throw error;
  }
  return data;
}

/** Tells the PC a clip (or file) is used up. If that fails, it comes back on the next update rather than lingering on the PC. */
function finish(id, how) {
  gone.add(id);
  const url = `/api/${shown.get(id)?.file ? 'outbox' : 'clips'}/${id}?how=${how}`;
  call('DELETE', url).catch(error => {
    if (error.status !== 404) gone.delete(id);
  });
}

// ---------- time ----------

function ago(created) {
  const seconds = (Date.now() - created) / 1000; // created: Unix milliseconds
  if (!(seconds >= 45)) return 'just now'; // also covers a PC clock that runs a little ahead
  const minutes = Math.round(seconds / 60);
  if (minutes < 60) return `${minutes} min ago`;
  const hours = Math.round(minutes / 60);
  return hours === 1 ? '1 hour ago' : `${hours} hours ago`;
}

function oneLine(text) {
  return text.replace(/\s+/g, ' ').trim();
}

// ---------- folding things away ----------

function foldAway(element, then) {
  if (reducedMotion.matches || !element.isConnected) { element.remove(); then?.(); return; }
  element.style.height = `${element.offsetHeight}px`;
  element.classList.add('leaving');
  requestAnimationFrame(() => requestAnimationFrame(() => { element.style.height = '0px'; }));
  let finished = false;
  const done = () => { if (finished) return; finished = true; element.remove(); then?.(); };
  element.addEventListener('transitionend', event => { if (event.propertyName === 'height') done(); });
  setTimeout(done, 600); // in case no transition ran
}

function forget(id) {
  const entry = shown.get(id);
  if (!entry) return;
  shown.delete(id);
  foldAway(entry.el, refresh);
}

// ---------- cards: things the PC sent ----------

function card(clip) {
  const el = document.createElement('article');
  el.className = 'clip-card';
  el.dataset.id = clip.id;
  const kind = clip.url ? 'Link' : 'Text';
  el.setAttribute('aria-label', `${kind} from your PC`);
  el.innerHTML = `
    <div class="clip-head">
      <span class="clip-kind">${clip.url ? LINK_ICON : TEXT_ICON}<span></span></span>
      <span class="clip-time"></span>
      <button class="btn btn-icon clip-dismiss" type="button" aria-label="Dismiss">${CLOSE_ICON}</button>
    </div>
    <p class="clip-text"></p>
    <button class="btn btn-plain btn-link clip-more" type="button" hidden>Show All</button>
    <p class="clip-note" role="status"></p>
    <div class="clip-actions">
      <button class="btn btn-filled btn-lg clip-copy" type="button"><span>Copy</span></button>
    </div>`;
  el.querySelector('.clip-kind span').textContent = kind;
  const text = el.querySelector('.clip-text');
  text.textContent = clip.text;
  text.classList.toggle('is-link', !!clip.url);

  const actions = el.querySelector('.clip-actions');
  if (clip.url) {
    const open = document.createElement('a');
    open.className = 'btn btn-tinted btn-lg clip-open';
    open.href = clip.url;
    open.target = '_blank';
    open.rel = 'noopener noreferrer';
    open.textContent = 'Open';
    open.addEventListener('click', () => {
      if (el.classList.contains('used')) return;
      el.classList.add('used');
      finish(clip.id, 'opened');
      setTimeout(() => forget(clip.id), 400);
    });
    actions.append(open);
  }

  const copy = el.querySelector('.clip-copy');
  copy.addEventListener('click', async () => {
    if (el.classList.contains('used')) return;
    const copied = await copyText(clip.text);
    if (!copied) {
      // Let them copy by hand: select the whole text so the iOS Copy menu is one tap away.
      text.classList.remove('clamped');
      el.querySelector('.clip-more').hidden = true;
      const range = document.createRange();
      range.selectNodeContents(text);
      const selection = document.getSelection();
      selection.removeAllRanges();
      selection.addRange(range);
      el.querySelector('.clip-note').textContent = 'Couldn’t copy automatically. Press and hold the text, then tap Copy.';
      return;
    }
    el.classList.add('used');
    copy.classList.add('done');
    copy.innerHTML = `${CHECK_ICON}<span>Copied</span>`;
    finish(clip.id, 'copied');
    setTimeout(() => forget(clip.id), COPIED_LINGER_MS);
  });

  el.querySelector('.clip-dismiss').addEventListener('click', () => {
    el.classList.add('used');
    finish(clip.id, 'dismissed');
    forget(clip.id);
  });

  el.querySelector('.clip-more').addEventListener('click', event => {
    text.classList.remove('clamped');
    event.currentTarget.hidden = true;
  });
  return el;
}

/** Long text shows its first lines and a "Show All" button (copy always takes the whole thing). */
function clampIfLong(el) {
  const text = el.querySelector('.clip-text');
  text.classList.add('clamped');
  const overflowing = text.scrollHeight > text.clientHeight + 2;
  if (!overflowing) text.classList.remove('clamped');
  el.querySelector('.clip-more').hidden = !overflowing;
}

// ---------- cards: files the PC sent ----------

function extensionOf(name) {
  const match = /\.([a-z0-9]{1,5})$/i.exec(name);
  return match ? match[1].toUpperCase().slice(0, 4) : 'FILE';
}

function fileCard(file) {
  const el = document.createElement('article');
  el.className = 'clip-card file-card';
  el.dataset.id = file.id;
  const kind = file.isPicture ? 'Photo' : VIDEO_TYPES.test(file.name) ? 'Video' : 'File';
  const preview = file.isPicture && file.size <= MAX_PREVIEW_BYTES;
  el.setAttribute('aria-label', `${kind} from your PC`);
  el.innerHTML = `
    <div class="clip-head">
      <span class="clip-kind">${file.isPicture ? PHOTO_ICON : FILE_ICON}<span></span></span>
      <span class="clip-time"></span>
      <button class="btn btn-icon clip-dismiss" type="button" aria-label="Dismiss">${CLOSE_ICON}</button>
    </div>
    ${preview ? `<img class="file-preview" decoding="async">
    <p class="photo-how">${COPY_ICON}<span></span></p>` : ''}
    <div class="file-line">
      <span class="file-tile" aria-hidden="true"></span>
      <span class="file-meta"><span class="file-name"></span><span class="file-size"></span></span>
    </div>
    <div class="clip-actions">
      <a class="btn btn-lg file-save ${preview ? 'btn-tinted' : 'btn-filled'}" download><span>Download</span></a>
      ${preview ? '<button class="btn btn-filled btn-lg file-done" type="button"><span>Done</span></button>' : ''}
    </div>`;
  el.querySelector('.clip-kind span').textContent = kind;
  el.querySelector('.file-name').textContent = file.name;
  el.querySelector('.file-size').textContent = formatBytes(file.size);
  el.querySelector('.file-tile').textContent = extensionOf(file.name);

  // A photo is mostly wanted on the clipboard (to paste into Messages), not saved. The page is plain http, where
  // browsers won't let a page put a picture on the clipboard, so the phone's own menu does it: touch and hold the
  // photo, then Copy. Nothing here may block that menu (no -webkit-touch-callout: none, no link around the image).
  const image = el.querySelector('.file-preview');
  const save = el.querySelector('.file-save');
  if (image) {
    el.classList.add('has-preview');
    image.alt = file.name;
    el.querySelector('.photo-how span').innerHTML = HOVER_POINTER.matches
      ? 'Right-click the picture, then <strong>Copy Image</strong>.'
      : 'Touch and hold the photo, then tap <strong>Copy</strong> to paste it anywhere.';
    image.addEventListener('error', () => { // too big, or a format this browser can't show (HEIC outside Safari)
      image.remove();
      el.classList.remove('has-preview');
      el.querySelector('.photo-how')?.remove();
      el.querySelector('.file-done')?.remove();
      save.classList.replace('btn-tinted', 'btn-filled');
    });
    image.src = `/api/outbox/${file.id}/preview`;
    el.querySelector('.file-done').addEventListener('click', () => {
      if (el.classList.contains('used')) return;
      el.classList.add('used');
      finish(file.id, 'done');
      forget(file.id);
    });
  }

  // A plain link, so the browser's own download (and its "Save" prompt) handles it; the PC marks it done when all of
  // it has arrived, and this card then says so and folds away.
  save.href = `/api/outbox/${file.id}`;
  save.setAttribute('aria-label', `Download ${file.name}`);
  save.addEventListener('click', () => {
    if (el.classList.contains('used')) return;
    save.querySelector('span').textContent = 'Downloading…';
    clearTimeout(save.reset);
    save.reset = setTimeout(() => { if (!el.classList.contains('used')) save.querySelector('span').textContent = 'Download'; }, 8000);
  });

  el.querySelector('.clip-dismiss').addEventListener('click', () => {
    el.classList.add('used');
    finish(file.id, 'dismissed');
    forget(file.id);
  });
  return el;
}

/** The phone has the whole file: show it on the button for a moment, then fold the card away. */
function downloaded(entry) {
  shown.delete(entry.clip.id);
  const el = entry.el;
  el.classList.add('used');
  const save = el.querySelector('.file-save');
  clearTimeout(save.reset);
  save.classList.add('done');
  save.innerHTML = `${CHECK_ICON}<span>Downloaded</span>`;
  el.querySelector('.file-done')?.remove();
  announce(`Downloaded ${entry.clip.name}`);
  setTimeout(() => foldAway(el, refresh), DOWNLOADED_LINGER_MS);
}

// ---------- rows: things sent from here ----------

function row(clip) {
  const li = document.createElement('li');
  li.className = 'row clip-row';
  li.dataset.state = 'sending';
  li.dataset.id = clip.id;
  li.innerHTML = `<div class="thumb">${clip.url ? LINK_ICON : TEXT_ICON}</div><div class="meta"><div class="name"></div><div class="status">Waiting for your PC…</div></div><div class="trailing"></div>`;
  li.querySelector('.name').textContent = oneLine(clip.text);
  const cancel = document.createElement('button');
  cancel.type = 'button';
  cancel.className = 'btn btn-plain btn-quiet';
  cancel.textContent = 'Cancel';
  cancel.setAttribute('aria-label', 'Cancel sending');
  cancel.addEventListener('click', () => {
    finish(clip.id, 'dismissed');
    forget(clip.id);
  });
  li.querySelector('.trailing').append(cancel);
  return li;
}

const FAREWELLS = { copied: 'Copied on your PC', opened: 'Opened on your PC', dismissed: 'Dismissed on your PC' };

/** The PC used up something sent from here: say so for a moment, then fold the row away. */
function farewell(entry, done) {
  shown.delete(entry.clip.id);
  const li = entry.el;
  li.dataset.state = done?.how === 'dismissed' ? 'ended' : 'sent';
  const said = FAREWELLS[done?.how] || 'Picked up on your PC';
  li.querySelector('.status').textContent = said;
  announce(`${said}: ${oneLine(entry.clip.text)}`);
  li.querySelector('.trailing').textContent = '';
  if (done?.how !== 'dismissed') li.querySelector('.thumb').innerHTML = CHECK_ICON;
  setTimeout(() => foldAway(li, refresh), FAREWELL_MS);
}

// ---------- keeping the screen in step with the PC ----------

function add(clip, file = false) {
  const mine = !file && clip.from !== 'computer';
  const el = file ? fileCard(clip) : mine ? row(clip) : card(clip);
  shown.set(clip.id, { clip, el, mine, file });
  if (mine) {
    outgoing.prepend(el);
  } else {
    incomingList.prepend(el);
    if (!reducedMotion.matches) el.classList.add('arriving');
  }
  return el;
}

function apply(data) {
  version = data.version;
  const files = data.files || [];
  const live = new Set([...data.clips, ...files].map(item => item.id));
  const done = new Map((data.done || []).map(entry => [entry.id, entry]));

  for (const [id, entry] of [...shown]) {
    if (live.has(id) || gone.has(id)) continue; // still waiting, or used up here (this page folds those away itself)
    if (entry.mine) farewell(entry, done.get(id));
    else if (entry.file && done.get(id)?.how === 'downloaded') downloaded(entry);
    else forget(id);
  }

  // Oldest first, so the newest ends up on top.
  const waiting = [...data.clips.map(clip => ({ item: clip, file: false })), ...files.map(file => ({ item: file, file: true }))]
    .sort((a, b) => a.item.created - b.item.created);
  const fresh = [];
  for (const { item, file } of waiting) {
    if (gone.has(item.id) || shown.has(item.id)) continue;
    fresh.push(add(item, file));
  }
  refresh();
  const arrived = fresh.filter(el => el.classList.contains('clip-card'));
  for (const el of arrived) if (!el.classList.contains('file-card')) clampIfLong(el);
  if (loaded && arrived.length) announce(arrived.length > 1 ? `${arrived.length} new from your PC` : `New ${whatIs(arrived[0])} from your PC`);
  loaded = true;
}

function whatIs(cardElement) {
  if (cardElement.classList.contains('file-card')) return cardElement.querySelector('.clip-kind span').textContent.toLowerCase();
  return cardElement.querySelector('.clip-text.is-link') ? 'link' : 'text';
}

function refresh() {
  const cards = incomingList.querySelectorAll('.clip-card:not(.leaving)').length;
  incoming.hidden = incomingList.children.length === 0;
  incomingCount.textContent = cards > 1 ? `${cards} waiting` : '';
  outgoing.hidden = outgoing.children.length === 0;
  for (const { clip, el, mine } of shown.values()) {
    if (!mine) el.querySelector('.clip-time').textContent = ago(clip.created);
  }
}

let controller = null;
let failures = 0;

async function poll() {
  for (;;) {
    if (document.hidden) {
      await new Promise(resolve => document.addEventListener('visibilitychange', resolve, { once: true }));
      continue;
    }
    controller = new AbortController();
    try {
      const response = await fetch(`/api/clips?after=${version}`, { cache: 'no-store', signal: controller.signal });
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      apply(await response.json());
      failures = 0;
    } catch (error) {
      if (error.name === 'AbortError') continue; // the page was hidden, or came back: ask again straight away
      failures++;
      if (failures === 2) checkConnection();
      await new Promise(resolve => setTimeout(resolve, Math.min(15_000, 1000 * 2 ** Math.min(failures, 4))));
    }
  }
}

// iOS freezes background pages; let go of the request when hidden and ask afresh when shown again.
document.addEventListener('visibilitychange', () => controller?.abort());
setInterval(refresh, 30_000);

// ---------- sending ----------

function updateComposer() {
  const text = field.value;
  sendButton.disabled = text.trim().length === 0 || composer.classList.contains('busy');
  pasteButton.hidden = !canPaste || text.length > 0;
  // grow with the text, up to a few lines, then scroll
  field.style.height = 'auto';
  field.style.height = `${field.scrollHeight}px`;
}

function say(text, isError = false) {
  note.textContent = text;
  note.classList.toggle('error', isError);
}

async function send() {
  const text = field.value;
  if (!text.trim() || composer.classList.contains('busy')) return;
  if (text.length > MAX_LENGTH) {
    say(`Too long to send (over ${MAX_LENGTH.toLocaleString()} characters).`, true);
    return;
  }
  composer.classList.add('busy');
  sendButton.textContent = 'Sending…';
  updateComposer();
  say('');
  try {
    const clip = await call('POST', '/api/clips', { text });
    field.value = '';
    field.blur();
    if (!shown.has(clip.id) && !gone.has(clip.id)) add(clip);
    refresh();
  } catch (error) {
    say(error.status ? error.message : 'Couldn’t send. Check that Taildrop is open on your PC.', true);
    if (!error.status) checkConnection();
  } finally {
    composer.classList.remove('busy');
    sendButton.textContent = 'Send';
    updateComposer();
  }
}

composer.addEventListener('submit', event => { event.preventDefault(); send(); });
field.addEventListener('input', () => { updateComposer(); if (note.classList.contains('error')) say(''); });
field.addEventListener('keydown', event => {
  if (event.key === 'Enter' && (event.metaKey || event.ctrlKey)) { event.preventDefault(); send(); }
});

// Reading the clipboard needs a secure (https) page; over Tailscale's plain http the field's own Paste menu does it.
const canPaste = window.isSecureContext && !!navigator.clipboard?.readText;
pasteButton.addEventListener('click', async () => {
  try {
    const text = await navigator.clipboard.readText();
    if (text) { field.value = text; updateComposer(); sendButton.focus(); }
  } catch {
    field.focus();
  }
});

updateComposer();
poll();

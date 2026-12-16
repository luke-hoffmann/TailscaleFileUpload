// Text and links, both ways, and files from the PC, one time each. Things the PC sends appear as cards at the top of
// the page (only then: with nothing from the PC, there is no card and no section): a big Copy (and Open, for a link)
// for text; Share and Copy for a file (Download only where a browser can do neither). Text sent from here waits in a
// short list until the PC copies it. Either way, something disappears from both screens as soon as it is used.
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
const POLL_STALL_MS = 40_000;      // the PC answers a clips poll within 25 s; past this the connection is gone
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
  const focused = document.activeElement;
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
  if (focused instanceof HTMLElement && focused.isConnected) focused.focus({ preventScroll: true });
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
  const gone = () => { element.remove(); element.release?.(); then?.(); };
  if (reducedMotion.matches || !element.isConnected) { gone(); return; }
  element.style.height = `${element.offsetHeight}px`;
  element.classList.add('leaving');
  requestAnimationFrame(() => requestAnimationFrame(() => { element.style.height = '0px'; }));
  let finished = false;
  const done = () => { if (finished) return; finished = true; gone(); };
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
    announce('Copied');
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
//
// Nothing from the PC should need saving first: a file is one tap from where it's going. On a secure (HTTPS) page,
// Share hands the real file to the phone's share sheet (Messages, Mail, WhatsApp, Save to Files, any app) and Copy
// puts a photo on the clipboard. The page fetches the bytes itself (/data, which doesn't use the file up), then tells
// the PC how it went. Over plain http browsers allow neither, so a photo falls back to the phone's own touch-and-hold
// menu and other files to Download.

const SHARE_ICON = '<svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="M12 14.5V3.5"/><path d="m7.75 7.5 4.25-4.25 4.25 4.25"/><path d="M8.5 10.5H7a2 2 0 0 0-2 2V19a2 2 0 0 0 2 2h10a2 2 0 0 0 2-2v-6.5a2 2 0 0 0-2-2h-1.5"/></svg>';
const PREFETCH_BYTES = 64 * 1024 * 1024; // files up to this size are fetched as soon as they arrive, so Share is instant
const MAX_CANVAS_PIXELS = 16_000_000;    // iOS refuses bigger canvases; a larger photo is copied slightly smaller
const USED_LINGER_MS = 1200;             // "Shared" / "Copied" stays on a file card this long

// Enough types for canShare: Chrome turns down files whose type it doesn't know; Safari takes anything.
const TYPES = {
  jpg: 'image/jpeg', jpeg: 'image/jpeg', png: 'image/png', gif: 'image/gif', webp: 'image/webp', heic: 'image/heic',
  heif: 'image/heif', avif: 'image/avif', bmp: 'image/bmp', pdf: 'application/pdf', txt: 'text/plain', csv: 'text/csv',
  mp4: 'video/mp4', mov: 'video/quicktime', m4v: 'video/x-m4v', webm: 'video/webm', mp3: 'audio/mpeg', m4a: 'audio/mp4',
  wav: 'audio/wav', zip: 'application/zip', json: 'application/json',
  doc: 'application/msword', docx: 'application/vnd.openxmlformats-officedocument.wordprocessingml.document',
  xls: 'application/vnd.ms-excel', xlsx: 'application/vnd.openxmlformats-officedocument.spreadsheetml.sheet',
  ppt: 'application/vnd.ms-powerpoint', pptx: 'application/vnd.openxmlformats-officedocument.presentationml.presentation'
};

function extensionOf(name) {
  const match = /\.([a-z0-9]{1,5})$/i.exec(name);
  return match ? match[1].toUpperCase().slice(0, 4) : 'FILE';
}

/** The phone's share sheet can take this file: secure pages only. */
function canShare(file) {
  if (!window.isSecureContext || typeof navigator.share !== 'function' || typeof navigator.canShare !== 'function') return false;
  const type = TYPES[/\.([a-z0-9]+)$/i.exec(file.name)?.[1].toLowerCase()] || 'application/octet-stream';
  try { return navigator.canShare({ files: [new File([''], file.name, { type })] }); } catch { return false; }
}

/** A picture can go straight on the clipboard: secure pages only. */
function canCopyPictures() {
  return window.isSecureContext && typeof navigator.clipboard?.write === 'function' && typeof ClipboardItem === 'function';
}

/**
 * Fetches a file's bytes for Share and Copy, once. This is not a download: the PC keeps it on offer until this page
 * says it was shared, copied or dismissed. state.progress, if set, hears how far along it is (0 to 1).
 */
function load(state) {
  if (state.loading) return state.loading;
  const { file } = state;
  state.loading = (async () => {
    const response = await fetch(`/api/outbox/${file.id}/data`, { cache: 'no-store', headers: { 'X-Taildrop': '1' } });
    if (!response.ok) {
      let message = 'Couldn’t get it from your PC. Try again.';
      try { message = (await response.json()).error || message; } catch { /* not JSON */ }
      const error = new Error(message);
      error.status = response.status;
      throw error;
    }
    const chunks = [];
    let received = 0;
    const reader = response.body.getReader();
    for (;;) {
      const { done, value } = await reader.read();
      if (done) break;
      chunks.push(value);
      received += value.length;
      state.progress?.(file.size ? Math.min(1, received / file.size) : 1);
    }
    const type = (response.headers.get('Content-Type') || '').split(';')[0];
    state.data = new File(chunks, file.name, { type });
    return state.data;
  })();
  state.loading.catch(() => { state.loading = null; }); // a later tap tries again
  return state.loading;
}

// Files are fetched one after another as they arrive (smaller files and pictures), so they're ready before anyone
// taps Share, without ten photos downloading at once. The queue itself holds on to nothing.
let prefetching = Promise.resolve();
function prefetch(state) {
  const run = prefetching.then(() => (state.card.isConnected ? load(state) : null));
  prefetching = run.then(() => {}, () => {});
  return run;
}

/** The photo as a PNG, the one picture type every browser puts on the clipboard. */
async function pngOf(state, image) {
  const data = await load(state);
  if (data.type === 'image/png') return new Blob([data], { type: 'image/png' });
  await image.decode(); // already showing (from the same bytes), so this is immediate
  const scale = Math.min(1, Math.sqrt(MAX_CANVAS_PIXELS / (image.naturalWidth * image.naturalHeight)));
  const canvas = document.createElement('canvas');
  canvas.width = Math.max(1, Math.round(image.naturalWidth * scale));
  canvas.height = Math.max(1, Math.round(image.naturalHeight * scale));
  canvas.getContext('2d').drawImage(image, 0, 0, canvas.width, canvas.height);
  const png = await new Promise(resolve => canvas.toBlob(resolve, 'image/png'));
  canvas.width = canvas.height = 0; // let iOS have the memory back now
  if (!png) throw new Error('Couldn’t make a picture to copy');
  return png;
}

function label(button, text) {
  button.querySelector('span').textContent = text;
}

function fileCard(file) {
  const el = document.createElement('article');
  el.className = 'clip-card file-card';
  el.dataset.id = file.id;
  const kind = file.isPicture ? 'Photo' : VIDEO_TYPES.test(file.name) ? 'Video' : 'File';
  const preview = file.isPicture && file.size <= MAX_PREVIEW_BYTES;
  const share = canShare(file);
  const copy = preview && canCopyPictures();
  const touchAndHold = preview && !copy; // plain http: the phone's own menu copies the photo, then Done
  el.setAttribute('aria-label', `${kind} from your PC`);
  el.innerHTML = `
    <div class="clip-head">
      <span class="clip-kind">${file.isPicture ? PHOTO_ICON : FILE_ICON}<span></span></span>
      <span class="clip-time"></span>
      <button class="btn btn-icon clip-dismiss" type="button" aria-label="Dismiss">${CLOSE_ICON}</button>
    </div>
    ${preview ? '<img class="file-preview" decoding="async">' : ''}
    ${touchAndHold ? `<p class="photo-how">${COPY_ICON}<span></span></p>` : ''}
    <div class="file-line">
      <span class="file-tile" aria-hidden="true"></span>
      <span class="file-meta"><span class="file-name"></span><span class="file-size"></span></span>
    </div>
    <p class="clip-note" role="status"></p>
    <div class="clip-actions"></div>
    ${!share && !preview && !window.isSecureContext ? '<p class="file-tip">Turn on HTTPS in Tailscale to share files straight into apps.</p>' : ''}`;
  el.querySelector('.clip-kind span').textContent = kind;
  el.querySelector('.file-name').textContent = file.name;
  el.querySelector('.file-size').textContent = formatBytes(file.size);
  el.querySelector('.file-tile').textContent = extensionOf(file.name);

  const state = { file, card: el, data: null, loading: null, progress: null, busy: false, url: null };
  const actions = el.querySelector('.clip-actions');
  const note = el.querySelector('.clip-note');
  const say = (text, isError = false) => { note.textContent = text; note.classList.toggle('info', !isError); };
  const image = el.querySelector('.file-preview');
  const used = (button, text, how) => {
    el.classList.add('used');
    button.classList.add('done');
    button.innerHTML = `${CHECK_ICON}<span>${text}</span>`;
    say('');
    finish(file.id, how);
    announce(`${text} ${file.name}`);
    setTimeout(() => forget(file.id), USED_LINGER_MS);
  };

  // Download: the fallback where this browser can't Share. A plain link, so the browser's own download (and its
  // "Save" prompt) handles it; the PC marks it done when all of it has arrived, and the card then folds away.
  const downloadButton = primary => {
    const save = document.createElement('a');
    save.className = `btn btn-lg file-save ${primary ? 'btn-filled' : 'btn-tinted'}`;
    save.download = '';
    save.href = `/api/outbox/${file.id}`;
    save.setAttribute('aria-label', `Download ${file.name}`);
    save.innerHTML = '<span>Download</span>';
    save.addEventListener('click', () => {
      if (el.classList.contains('used')) return;
      label(save, 'Downloading…');
      clearTimeout(save.reset);
      save.reset = setTimeout(() => { if (!el.classList.contains('used')) label(save, 'Download'); }, 8000);
    });
    return save;
  };

  // Secondary action first, the main one last (on the right): [Copy][Share], [Download][Copy], [Download][Done].
  if (!share) actions.append(downloadButton(!copy && !touchAndHold));

  if (copy) {
    const copyButton = document.createElement('button');
    copyButton.type = 'button';
    copyButton.className = `btn btn-lg file-copy ${share ? 'btn-tinted' : 'btn-filled'}`;
    copyButton.innerHTML = '<span>Copy</span>';
    copyButton.setAttribute('aria-label', `Copy ${file.name}`);
    copyButton.addEventListener('click', async () => {
      if (el.classList.contains('used') || state.busy) return;
      state.busy = true;
      label(copyButton, 'Copying…');
      try {
        // write() runs inside the tap; the picture itself may follow (Safari waits for the promise).
        await navigator.clipboard.write([new ClipboardItem({ 'image/png': pngOf(state, image) })]);
      } catch {
        label(copyButton, 'Copy');
        say(share ? 'Couldn’t copy this photo. Tap Share, then Copy.' : 'Couldn’t copy this photo.', true);
        return;
      } finally {
        state.busy = false;
      }
      used(copyButton, 'Copied', 'copied');
    });
    actions.append(copyButton);
  }

  if (share) {
    const shareButton = document.createElement('button');
    shareButton.type = 'button';
    shareButton.className = 'btn btn-filled btn-lg file-share';
    shareButton.innerHTML = `${SHARE_ICON}<span>Share</span>`;
    shareButton.setAttribute('aria-label', `Share ${file.name}`);
    shareButton.addEventListener('click', async () => {
      if (el.classList.contains('used') || state.busy) return;
      state.busy = true;
      say('');
      try {
        let data = state.data;
        if (!data) { // a big file, fetched now; the button shows how far along it is
          label(shareButton, 'Getting…');
          state.progress = part => label(shareButton, `Getting… ${Math.round(part * 100)}%`);
          try { data = await load(state); }
          catch (error) {
            say(error.status ? error.message : 'Couldn’t get it from your PC. Try again.', true);
            if (error.status === 404 || error.status === 410) { el.classList.add('used'); setTimeout(() => forget(file.id), 2500); }
            return;
          } finally {
            state.progress = null;
            label(shareButton, 'Share');
          }
        }
        if (!navigator.canShare({ files: [data] })) { // this browser won't share this type after all
          shareButton.replaceWith(downloadButton(true));
          return;
        }
        try {
          await navigator.share({ files: [data] }); // only the file: added text would arrive as a second item
        } catch (error) {
          if (error.name === 'AbortError') return; // closed the share sheet: still here for another go
          // Fetching took longer than the browser lets a tap count; it's ready now, so the next tap shares at once.
          say(error.name === 'NotAllowedError' ? 'Ready. Tap Share again.' : 'Couldn’t open the share sheet.', error.name !== 'NotAllowedError');
          return;
        }
        used(shareButton, 'Shared', 'shared');
      } finally {
        state.busy = false;
      }
    });
    actions.append(shareButton);
  }

  if (image) {
    el.classList.add('has-preview');
    image.alt = file.name;
    if (touchAndHold) {
      // Over plain http no page may put a picture on the clipboard, so the phone's own menu does it: touch and hold
      // the photo, then Copy (or Share). Nothing here may block that menu (no -webkit-touch-callout: none, no link
      // around the image).
      el.classList.add('has-done');
      el.querySelector('.photo-how span').innerHTML = HOVER_POINTER.matches
        ? 'Right-click the picture, then <strong>Copy Image</strong>.'
        : 'Touch and hold the photo, then tap <strong>Copy</strong> or <strong>Share</strong>.';
      const done = document.createElement('button');
      done.type = 'button';
      done.className = 'btn btn-filled btn-lg file-done';
      done.innerHTML = '<span>Done</span>';
      done.addEventListener('click', () => {
        if (el.classList.contains('used')) return;
        el.classList.add('used');
        finish(file.id, 'done');
        forget(file.id);
      });
      actions.append(done);
    }
    image.addEventListener('error', () => { // too big, or a format this browser can't show (HEIC outside Safari)
      image.remove();
      el.classList.remove('has-preview', 'has-done');
      el.querySelector('.photo-how')?.remove();
      el.querySelector('.file-done')?.remove();
      el.querySelector('.file-copy')?.remove();
      el.querySelector('.file-save')?.classList.replace('btn-tinted', 'btn-filled');
    });
    if (share || copy) {
      // One fetch serves the preview, Copy and Share.
      prefetch(state).then(data => {
        if (!data || !el.isConnected) return; // gone already
        state.url = URL.createObjectURL(data);
        image.src = state.url;
      }, () => { image.src = `/api/outbox/${file.id}/preview`; });
    } else {
      image.src = `/api/outbox/${file.id}/preview`;
    }
  } else if (share && file.size <= PREFETCH_BYTES) {
    prefetch(state);
  }

  el.release = () => { // the card is gone: let go of the bytes
    if (state.url) URL.revokeObjectURL(state.url);
    state.data = null;
    state.loading = null;
    state.url = null;
  };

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
  if (save) {
    clearTimeout(save.reset);
    save.classList.add('done');
    save.innerHTML = `${CHECK_ICON}<span>Downloaded</span>`;
  }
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
    const request = controller = new AbortController();
    // The PC answers within 25 s even with nothing new; a connection dropped without a word is given up on.
    let stalled = false;
    const watchdog = setTimeout(() => { stalled = true; request.abort(); }, POLL_STALL_MS);
    try {
      const response = await fetch(`/api/clips?after=${version}`, { cache: 'no-store', signal: request.signal });
      if (!response.ok) throw new Error(`HTTP ${response.status}`);
      apply(await response.json());
      failures = 0;
    } catch (error) {
      if (error.name === 'AbortError' && !stalled) continue; // the page was hidden, or came back: ask again straight away
      failures++;
      if (failures === 2) checkConnection();
      await new Promise(resolve => setTimeout(resolve, Math.min(15_000, 1000 * 2 ** Math.min(failures, 4))));
    } finally {
      clearTimeout(watchdog);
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

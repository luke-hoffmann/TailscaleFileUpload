// Home screen: the ways to send things to the PC, and the one-time "Share to Taildrop" setup. Everything else
// lives in transfers.js (queue, list, connection), scan.js (the scanner) and clips.js (text, links and files, both ways).

import { connection, onConnectionChange, sendFiles } from './transfers.js';
import { scanDocument, scanFromLibrary, scanToPdf } from './scan.js';
import './clips.js';

const $ = selector => document.querySelector(selector);
const scan = $('#scan');
const scanHint = $('#scanHint');
const scanHintDefault = scanHint.textContent;
const scanPdf = $('#scanPdf');
const scanPdfHint = $('#scanPdfHint');
const scanPdfHintDefault = scanPdfHint.textContent;
const library = $('#library');
const files = $('#files');

$('#choose').addEventListener('click', () => files.click());
files.addEventListener('change', () => {
  const chosen = [...files.files];
  files.value = '';
  sendFiles(chosen);
});

scan.addEventListener('click', scanDocument);
scanPdf.addEventListener('click', scanToPdf);
library.addEventListener('click', scanFromLibrary);

// If the PC could not load its scanning engine, say so plainly and keep plain sending working.
onConnectionChange(() => {
  const unavailable = connection.online === true && connection.scan === false;
  scan.disabled = unavailable;
  scanPdf.disabled = unavailable;
  library.hidden = unavailable;
  scanHint.textContent = unavailable ? 'Not available on this computer. You can still send files.' : scanHintDefault;
  scanPdfHint.textContent = unavailable ? 'Not available on this computer' : scanPdfHintDefault;
});

// ---------- Share to Taildrop: setting up the iOS Shortcut ----------

const shareSheet = $('#shareSheet');
const shareUrl = $('#shareUrl');
const copyShareUrl = $('#copyShareUrl');
shareUrl.value = `${location.origin}/api/share`;

function openShareSetup() {
  shareSheet.hidden = false;
  $('#app').setAttribute('inert', '');
  document.body.style.overflow = 'hidden';
  $('#shareTitle').focus({ preventScroll: true });
}

function closeShareSetup() {
  shareSheet.hidden = true;
  $('#app').removeAttribute('inert');
  document.body.style.overflow = '';
  $('#shareSetup').focus({ preventScroll: true });
}

$('#shareSetup').addEventListener('click', openShareSetup);
$('#shareDone').addEventListener('click', closeShareSetup);
document.addEventListener('keydown', event => { if (event.key === 'Escape' && !shareSheet.hidden) closeShareSetup(); });

copyShareUrl.addEventListener('click', async () => {
  // Select-and-copy works over plain http (this page); the Clipboard API only exists on HTTPS pages.
  shareUrl.focus();
  shareUrl.setSelectionRange(0, shareUrl.value.length);
  let copied = false;
  try { copied = document.execCommand('copy'); } catch { copied = false; }
  if (!copied && navigator.clipboard) {
    try { await navigator.clipboard.writeText(shareUrl.value); copied = true; } catch { /* left selected to copy by hand */ }
  }
  copyShareUrl.textContent = copied ? 'Copied' : 'Selected';
  setTimeout(() => { copyShareUrl.textContent = 'Copy'; }, 2000);
});

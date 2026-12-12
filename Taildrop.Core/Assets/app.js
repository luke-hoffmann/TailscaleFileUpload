// Home screen: the ways to send things to the PC. Everything else lives in transfers.js (queue, list,
// connection), scan.js (the scanner) and clips.js (text and links, both ways).

import { connection, onConnectionChange, sendFiles } from './transfers.js';
import { takePhoto } from './scan.js';
import './clips.js';

const $ = selector => document.querySelector(selector);
const scan = $('#scan');
const scanHint = $('#scanHint');
const scanHintDefault = scanHint.textContent;
const library = $('#library');
const files = $('#files');

$('#choose').addEventListener('click', () => files.click());
files.addEventListener('change', () => {
  const chosen = [...files.files];
  files.value = '';
  sendFiles(chosen);
});

scan.addEventListener('click', takePhoto);
library.addEventListener('click', () => $('#photos').click());

// If the PC could not load its scanning engine, say so plainly and keep plain sending working.
onConnectionChange(() => {
  const unavailable = connection.online === true && connection.scan === false;
  scan.disabled = unavailable;
  library.hidden = unavailable;
  scanHint.textContent = unavailable ? 'Not available on this computer. You can still send files.' : scanHintDefault;
});

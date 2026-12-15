# Taildrop

A tiny Tailscale-only path from your phone to a temporary inbox on your PC, packaged as a single portable `.exe`.
Send photos and files, or **scan documents with the live camera**: point at a page and it is found, taken and
sharpened from close-ups, and arrives on the PC as a clean, high-resolution JPEG, or, for a stapled packet, all
pages as **one PDF**. Nothing is saved on the phone. **Links and text go both ways**, one time each: copy, press one
button, paste on the other device. When you want to, the PC can also **send photos and files to the phone**.

## Use

1. Copy `Taildrop.exe` to the computer (see [Get the exe](#get-the-exe)) and connect both the computer and phone to Tailscale.
   Once per tailnet, turn on **HTTPS Certificates** (Tailscale admin console → DNS) so the phone gets the live camera
   and one-tap **Share** and **Copy** for things from the PC (see [HTTPS](#https)).
2. Double-click `Taildrop.exe`. The window shows a QR code; scan it with the phone (or **Copy link**).
3. On the phone, pick an action:
   - **Scan Document**: point the camera at a page (see [Live scanning](#live-scanning)). Without HTTPS it takes a
     photo instead, which lands in the inbox about a second later.
   - **Scan to PDF**: photograph the pages one after another; they all go into a single PDF.
   - **Send Photos or Files**: pick anything from the photo library or Files, exactly as before.
4. On the PC, select files in the inbox and drag them into any Explorer folder, or use **Save selected** / **Save all**.
   Double-click opens a file, **F2** renames it, **Delete** removes it. As in Explorer, select several files and press
   **F2** to give them one name: they become `Trip (1).jpg`, `Trip (2).png`, ... in list order, each keeping its type.
5. For a link or some text, see [Text & links](#text--links). To send files the other way, see
   [PC → phone files](#pc--phone-files).

Tip: in Safari use *Share → Add to Home Screen* so Taildrop is one tap away. To send a PDF or photo you already
have open, without saving it first, add Taildrop to the iPhone's Share menu: see [Share from other apps](#share-from-other-apps).

Everything lives in a temporary inbox until you drag or save copies somewhere permanent. Closing the desktop
window stops the receiver and permanently deletes the inbox.

## Text & links

A one-time clipboard between the two devices, for the link or snippet you'd otherwise email to yourself.

- **PC → phone:** copy a link or text on the PC, then click **Send clipboard** in Taildrop's **Share** card (or press
  **Ctrl+V** in its window). It pops up at the top of the phone page by itself with a big **Copy** button, plus **Open** for a link.
- **Phone → PC:** paste into **Text & Links** on the phone page and tap **Send**. It appears in the PC's **Share**
  card with **Copy** (and **Open** for a link); double-clicking the row copies too.
- **One time:** as soon as it is copied, opened or dismissed, on either side, it disappears from both screens. The
  sender sees what happened ("Your phone copied it"). Clips are kept in memory only, never on disk, and are gone when
  Taildrop closes.
- Up to 100,000 characters. Copied files and pictures go as [PC → phone files](#pc--phone-files); from the phone,
  use **Send Photos or Files**.
- **Copy** works over plain `http` too. Reading the clipboard needs [HTTPS](#https): with it the phone page has a
  **Paste** button; without it you paste with the text field's own **Paste** menu.

## PC → phone files

Phone → PC is the main path, so the phone page shows nothing from the PC until you send something.

- **Send:** in the PC's **Share** card click **Send files…**, drop files anywhere on the Taildrop window, or copy
  files or a picture (say, a screenshot) and press **Ctrl+V** / **Send clipboard**.
- **Nothing to download:** a **From Your PC** card pops up at the top of the page. Tap **Share** and the iPhone's
  own share sheet opens with the real file: Messages, Mail, WhatsApp, Notes, *Save to Files*, *Save Image*, any app.
  For a photo, **Copy** puts the picture itself on the clipboard to paste anywhere.
- Files up to 64 MB are fetched as soon as they arrive, so Share opens at once. A bigger one is fetched when you tap
  (the button counts up); if that takes too long for Safari, the card says *Ready. Tap Share again.*
- **Without HTTPS** (plain `http`) browsers allow neither, so it falls back: touch and hold a photo, then **Copy** or
  **Share**, then tap **Done**; other files get **Download** (*Files › Downloads*). The PC window says how to turn
  HTTPS on.
- **One time:** once shared, copied, downloaded, done or dismissed it leaves both screens, and the PC says so
  ("Your phone shared Lease.pdf"). Closing the share sheet without picking an app keeps it. **Cancel** on the PC
  takes it back. Up to 50 can wait at once.
- Files you pick or drop are sent from where they are, not copied; moving or deleting one takes it off the phone.
  Pasted pictures are held in the temporary inbox's hidden `.outbox` folder and deleted once used up or on close.

## HTTPS

The live camera, Share and Copy for files from the PC, and the phone's Paste button need a secure `https` page.
Tailscale gives your computer a real certificate for its tailnet name, once **HTTPS Certificates** is on for the
tailnet:

1. Open the Tailscale admin console → **DNS** (Taildrop's window links there: *Live camera and one-tap Share: turn on
   HTTPS ›* under the QR code).
2. Under **HTTPS Certificates**, click **Enable HTTPS**. MagicDNS must be on too (it is by default).
3. Restart Taildrop and scan the new QR code: it now reads `https://<your-computer>.<tailnet>.ts.net`.

Taildrop then runs `tailscale serve` for as long as its window is open: the receiver listens on this computer only
and Tailscale publishes it to your own tailnet (never the internet; Funnel is not used). The first visit after
starting can take a few seconds while Tailscale fetches the certificate; Taildrop asks for it as soon as it starts.
Without HTTPS everything else works as before over plain `http`.

## Live scanning

1. Point the phone at the page. A green outline follows the paper; hold still for a moment and the page is taken.
2. The bottom panel shows a small map of the page and a **Detail** meter. Move the phone **closer** and sweep slowly
   over the page: the amber areas on the map are where the print still needs more pixels, and they clear as you go.
3. When every part of the page with print on it is sharp (about 300 dpi), the page finishes by itself, is saved to
   the PC's inbox and shown. Tap **Finish** to stop early with what you have.
4. Change the look (**Auto**, **Gray**, **B&W**, **Original**) or **Rotate** if you like, then **Looks Good**. The
   camera never closed, so you're straight back to scanning: turn the page and it starts again. **Retake** removes
   the page from the PC and lets you scan it again.

How it works: the phone shows its own camera, so the picture never lags. Over one WebSocket the PC answers, a few
times a second, where the page is in a small frame. Once the page is taken, every close-up is placed on the page by
matching it against the first frame, then aligned to a fraction of a pixel. Wherever it saw the paper with more pixels
(and not blurred by shake), it replaces what was there, matched to the page's brightness and feathered in so no seams
show. A page already lying a few inches from the camera may be done straight away. The PC recognises a page it has
just scanned, so it waits for you to turn to the next one.

The live camera needs [HTTPS](#https); without it **Scan Document** takes a photo instead.

## Photo scanning

- The PC (not the phone) does the work: the phone uploads the original full-resolution photo, the PC finds the
  paper, removes perspective, evens out the lighting and saves the finished page. That is why it is fast, sharp and
  needs nothing installed on the phone.
- It follows the **whole outline** of the paper, not just four corners, so curled receipts, folded sheets and
  dog-eared corners come out complete and rectangular. A folded-over corner is unfolded to where the corner would
  be, and anything inside the page that isn't paper (the table showing where a corner is folded away, a sliver
  of desk at an edge) is filled with the paper's own color. Page proportions (A4, Letter, receipts) are recovered
  from the perspective, and output is never upscaled.
- Only the one sheet is scanned: other sheets of a packet, a folded-back tab against a corner, or a magazine next
  to the page are left out.
- After a scan you can switch the look (**Auto**, **Gray**, **B&W**, **Original**), **Rotate**, **Retake**, or
  **Adjust** the edges: drag the corners, or pull an edge to follow a bend. The same inbox file is replaced in place.
  If the page can't be found with confidence (for example a sheet buried under pens and other papers), the edge
  editor opens by itself.
- **Scan Next Page** keeps going; each page is its own JPEG, named `Scan 2026-10-02 at 14.31.05.jpg`.
- **Scan to PDF** scans the same way, page after page, but everything goes into one `Scan 2026-10-02 at 14.31.05.pdf`
  that looks like it came off a document scanner: one clean page image per sheet, on the real paper size (Letter,
  A4 or Legal when the page's proportions match; receipts and cards keep their own shape), at up to 300 dpi.
  B&W pages are stored as crisp 1-bit images. Every page keeps the same Auto / Gray / B&W / Original, Rotate,
  Adjust and Retake (a retaken page keeps its place); **Previous** and **Next** flip between pages. The PDF on
  the PC is rewritten after every change, so it is always complete. Tap the PDF in *Sent to PC* to add more pages.
- Photos taken from the page's camera button are not added to your photo library, and live camera frames are never
  stored anywhere except the finished pages in the PC's inbox.

Tips for the best result: good light, the whole page in the frame, any contrasting surface behind it.

### How well it works

Measured with `tools/ScanBench` (see its README): 352 synthetic 12 MP photos of real document pages on 3D
paper with exact ground truth, 44 photos of a page with a packet's folded-back sheet against a corner, and
2,142 real phone video frames from the SmartDoc 2015 benchmark. IoU is the outline's overlap with the true page
(1.0 = perfect). "Missing" is paper left out; MS-SSIM compares the scan with the perfect flat page (higher is
better).

| | before | now |
|---|---|---|
| Synthetic: IoU / missing paper / MS-SSIM | 0.894 / 8.1% / 0.51 | **0.969 / 2.2% / 0.67** |
| ... folded corner (dog-ear) | 0.932 | **0.988** |
| ... half / tri-fold creases | 0.879 | **0.981** |
| ... another sheet touching a corner | 0.803 | **0.990** |
| ... crumpled | 0.971 | **0.990** |
| Folded-back tab against a corner (IoU / foreign area) | n/a | **0.985 / 0.4%** |
| SmartDoc real frames: IoU / frames within 0.9 IoU | 0.732 / 60% | **0.849 / 76%** |
| ... white paper on a white desk | 0.355 | **0.704** |

Still hard: a sheet on a cluttered desk under pens and cables with other papers beneath it (SmartDoc
background 5), where the edge editor opens instead.

## Share from other apps

The iPhone only lists apps in its Share menu, not web pages, so Taildrop gets there with a one-time iOS Shortcut.
After that, tap **Share** in Photos, Files, Safari, Mail or any app showing a PDF or photo, pick **Taildrop**, and the
file lands in the inbox with its own name. The phone page walks you through it (**Share to Taildrop from other apps**,
with this PC's address and a Copy button); in short, a new shortcut named Taildrop with *Show in Share Sheet* on,
receiving only Files, Images, Media and PDFs, and:

1. **Repeat with Each** item in **Shortcut Input**
2. inside it, **Get Contents of URL** with this PC's share address (only the typed address: Shortcuts
   fills in **Repeat Item** there by itself, which fails with *couldn't convert from Rich Text to URL*; clear it): Method **POST**, header
   **X-Taildrop** = `1`, Request Body **Form** with a **File** field `file` = **Repeat Item**
3. after the repeat, **Show Notification** "Sent to your PC"

The share address is the phone page's own address plus `/api/share`: `https://<this PC>.<tailnet>.ts.net/api/share`
with [HTTPS](#https) on, `http://<this PC's Tailscale IP>:8787/api/share` without. The setup guide shows the right
one with a Copy button. Turning HTTPS on or off later changes it, so update the shortcut then. Like the phone page,
it works while Taildrop is open on the PC. `/api/share` accepts any number of files per form and skips plain text fields; the `X-Taildrop`
header keeps other web pages open on the phone from dropping files into the inbox.

## Get the exe

Taildrop.exe is a self-contained build artifact and isn't committed to this repo. On Linux,
`tools/build-exe.sh` cross-builds it and zips it to `dist/Taildrop.zip` (it fetches Microsoft's .NET 8 SDK on first
run). Or build it yourself on Windows:

```powershell
cd TaildropApp
dotnet publish -c Release -r win-x64
```

The finished file is at `TaildropApp\bin\Release\net8.0-windows\win-x64\publish\Taildrop.exe`. Copy just that one
file anywhere: no Node.js, no PowerShell, no .NET install. It is larger than a plain file receiver because it
includes OpenCV for scanning.

## Requirements

- Windows 10 or 11, x64
- Tailscale connected on both devices; for the live camera and one-tap Share and Copy on the phone, [HTTPS](#https)
  on for the tailnet (and Tailscale Serve allowed, which it is unless an admin has turned it off)
- The Microsoft Visual C++ Redistributable (x64) for scanning; most PCs already have it. If the phone shows
  *"Not available on this computer"* under Scan Document, installing it is the fix; sending files keeps working either way.

If Windows Firewall prompts for Taildrop, allow the Tailscale/private connection only. Tailscale Funnel (which would
make a page public) is neither used nor needed.

## What it does

- With HTTPS: listens only on 127.0.0.1, published to your tailnet by `tailscale serve` while the window is open (the
  serve process is tied to Taildrop, so it ends even if Taildrop crashes). Without: listens only on this computer's
  Tailscale IPv4 address. Never on Wi-Fi or the public internet. Anyone on your
  tailnet who opens the page can send files and see text waiting for the phone, just like your own phone can.
- Answers clipboard and PC → phone file requests only when addressed by IP or Tailscale name, so a web page can't
  use DNS tricks to read them. Only files you chose to send are served, never the inbox or anything else on the PC.
- Streams file bytes straight to disk without buffering whole files in memory; interrupted uploads never appear as
  finished files (temporary `.part` files).
- Never overwrites: same-named files get `(1)`, `(2)`, and so on.
- Runs one desktop instance at a time.
- Spawns a small watcher (the same exe in a hidden mode) that deletes the temporary inbox if the app is closed,
  force-killed or crashes.

## Look and feel

- Both screens follow the system's light or dark setting. The desktop window also follows Windows High Contrast and
  switches the moment you change it.
- Text meets WCAG AA contrast (4.5:1), control edges 3:1. Phone buttons are at least 44pt and text follows the
  phone's text size; the scan look picker works with arrow keys and screen readers announce new clips.
- Colours, type sizes and corner radii are design tokens: the CSS variables at the top of
  `Taildrop.Core/Assets/styles.css`, and `TaildropApp/Theme.cs` for the desktop. Both use the same names
  (accent, accent soft, secondary text, danger) and the same green and red.

## Project layout

| Folder | What it is |
|---|---|
| `Taildrop.Core/` | The receiver (Kestrel HTTP server, the live scanner's WebSocket in `TaildropServer.Live.cs`, `tailscale serve` in `Tailscale.cs`), the phone page (`Assets/`, embedded into the exe) and the scanning engine (`Scanning/`: page detection with a trained page ranker, edge tracing, flattening, clean-up, enhancement, and `DetailCanvas` for building a page from close-ups). Plain .NET 8, builds and tests on any OS. |
| `TaildropApp/` | The Windows desktop window (WinForms) that hosts the receiver. |
| `Taildrop.Core.Tests/` | Unit and integration tests, including synthetic photos of tilted, bent and curled pages. |
| `tools/DevHost/` | Runs the real receiver and phone page on a laptop of any OS, for development. |
| `tools/e2e/` | Browser tests of the phone page in an iPhone-sized Chromium (Playwright). |
| `tools/ScanBench/` | Scanner benchmark (synthetic 3D-paper photos, SmartDoc 2015) and the page-ranker training script. |
| `Tracedrop/` | A separate app (picture to DXF/SVG/PDF tracer) kept here until it gets its own repository; see `Tracedrop/README.md`. Not part of Taildrop.exe. |

### Developing

```bash
dotnet test Taildrop.Core.Tests                                      # engine + server tests (Linux/macOS/Windows)
dotnet run --project tools/DevHost                                     # phone page at http://127.0.0.1:8787
dotnet run --project tools/DevHost -- --serve                          # ...and at https://<this computer>.ts.net for a phone
                                                                       # type "send <text>", "copy", "list" to act as the PC's Share card,
                                                                       # "file <path>", "unfile", "files" to offer a file to the phone

# browser tests: needs Chromium (set PLAYWRIGHT_BROWSERS_PATH, or CHROMIUM_PATH to a Chromium binary, or let Playwright download one)
# SamplePhotos also writes live-camera.mjpeg, the fake camera the live scanner tests film
TAILDROP_SAMPLES_DIR=/tmp/samples dotnet test Taildrop.Core.Tests --filter SamplePhotos
dotnet build tools/DevHost && (cd tools/e2e && npm install) && SAMPLES=/tmp/samples node tools/e2e/phone.e2e.mjs
# (CHROMIUM=/path/to/chrome uses an installed browser instead of Playwright's own)
```

Building the WinForms project itself needs Windows, or `tools/build-exe.sh` on Linux (Microsoft's .NET 8 SDK, which
includes the Windows Desktop SDK; Ubuntu's own `dotnet` package doesn't).
In a desktop browser, `http://127.0.0.1` counts as a secure page, so the live camera works with a webcam against
DevHost without any HTTPS setup.

## Third-party software

OpenCV and OpenCvSharp (Apache-2.0) for scanning, QRCoder (MIT) for the QR code. See `THIRD_PARTY_NOTICES.md`.

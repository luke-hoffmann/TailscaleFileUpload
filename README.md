# Taildrop

A tiny Tailscale-only path from your phone to a temporary inbox on your PC, packaged as a single portable `.exe`.
Send photos and files, or **scan documents straight from the phone camera**: the page is found, flattened and
arrives on the PC as a clean, full-resolution JPEG. Nothing is saved on the phone. **Links and text go both ways**,
one time each: copy, press one button, paste on the other device. When you want to, the PC can also **send photos and
files to the phone**.

## Use

1. Copy `Taildrop.exe` to the computer (see [Get the exe](#get-the-exe)) and connect both the computer and phone to Tailscale.
2. Double-click `Taildrop.exe`. The window shows a QR code; scan it with the phone (or **Copy link**).
3. On the phone, pick one of two actions:
   - **Scan Document**: take a photo of a page or receipt. It lands in the inbox about a second later.
   - **Send Photos or Files**: pick anything from the photo library or Files, exactly as before.
4. On the PC, select files in the inbox and drag them into any Explorer folder, or use **Save selected** / **Save all**.
   Double-click opens a file, **F2** renames it, **Delete** removes it.
5. For a link or some text, see [Text & links](#text--links). To send files the other way, see
   [PC → phone files](#pc--phone-files).

Tip: in Safari use *Share → Add to Home Screen* so Taildrop is one tap away.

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
- The phone page is plain `http` over Tailscale, where browsers don't let a page read the clipboard, so on the phone
  you paste with the text field's own **Paste** menu. **Copy** works normally.

## PC → phone files

Phone → PC is the main path, so the phone page shows nothing from the PC until you send something.

- **Send:** in the PC's **Share** card click **Send files…**, drop files anywhere on the Taildrop window, or copy
  files or a picture (say, a screenshot) and press **Ctrl+V** / **Send clipboard**.
- **Photos are for copying:** a **From Your PC** card pops up at the top of the page with the photo. Touch and hold
  it, tap **Copy**, and paste it into Messages or anywhere; tap **Done** when finished. Nothing lands in Files or
  Photos unless you want it (**Download**, or *Save to Photos* in the same menu). There's no one-tap Copy button
  because the page is plain `http`, where browsers won't let a page put a picture on the clipboard.
- **Other files:** tap **Download** (iPhone saves to *Files › Downloads*).
- **One time:** once downloaded, done or dismissed it leaves both screens, and the PC says so. **Cancel** on the PC
  takes it back. Up to 50 can wait at once.
- Files you pick or drop are sent from where they are, not copied; moving or deleting one takes it off the phone.
  Pasted pictures are held in the temporary inbox's hidden `.outbox` folder and deleted after download or on close.

## Scanning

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
- Photos taken from the page's camera button are not added to your photo library.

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
- Tailscale connected on both devices
- The Microsoft Visual C++ Redistributable (x64) for scanning; most PCs already have it. If the phone shows
  *"Not available on this computer"* under Scan Document, installing it is the fix; sending files keeps working either way.

If Windows Firewall prompts for Taildrop, allow the Tailscale/private connection only. Tailscale Funnel is neither
used nor needed.

## What it does

- Listens only on this computer's Tailscale IPv4 address, never on Wi-Fi or the public internet. Anyone on your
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
| `Taildrop.Core/` | The receiver (Kestrel HTTP server), the phone page (`Assets/`, embedded into the exe) and the scanning engine (`Scanning/`: page detection with a trained page ranker, edge tracing, flattening, clean-up, enhancement). Plain .NET 8, builds and tests on any OS. |
| `TaildropApp/` | The Windows desktop window (WinForms) that hosts the receiver. |
| `Taildrop.Core.Tests/` | Unit and integration tests, including synthetic photos of tilted, bent and curled pages. |
| `tools/DevHost/` | Runs the real receiver and phone page on a laptop of any OS, for development. |
| `tools/e2e/` | Browser tests of the phone page in an iPhone-sized Chromium (Playwright). |
| `tools/ScanBench/` | Scanner benchmark (synthetic 3D-paper photos, SmartDoc 2015) and the page-ranker training script. |

### Developing

```bash
dotnet test Taildrop.Core.Tests                                      # engine + server tests (Linux/macOS/Windows)
dotnet run --project tools/DevHost                                     # phone page at http://127.0.0.1:8787
                                                                       # type "send <text>", "copy", "list" to act as the PC's Share card,
                                                                       # "file <path>", "unfile", "files" to offer a file to the phone

# browser tests: needs Chromium (set PLAYWRIGHT_BROWSERS_PATH or let Playwright download one)
TAILDROP_SAMPLES_DIR=/tmp/samples dotnet test Taildrop.Core.Tests --filter SamplePhotos
dotnet build tools/DevHost && (cd tools/e2e && npm install) && SAMPLES=/tmp/samples node tools/e2e/phone.e2e.mjs
# (CHROMIUM=/path/to/chrome uses an installed browser instead of Playwright's own)
```

Building the WinForms project itself needs Windows, or `tools/build-exe.sh` on Linux (Microsoft's .NET 8 SDK, which
includes the Windows Desktop SDK; Ubuntu's own `dotnet` package doesn't).

## Third-party software

OpenCV and OpenCvSharp (Apache-2.0) for scanning, QRCoder (MIT) for the QR code. See `THIRD_PARTY_NOTICES.md`.

# Notes for Claude

## The Taildrop paradigm (owner's rule for every feature)

No saving files, no manual copy and paste. Anything that arrives (on the phone or the PC) is one tap away from where
it's going: **tap to put it on the clipboard, or tap to share it straight into an app.** Never make "download it,
then find it, then open it" the main path.

- Phone: **Copy** and **Share** buttons (the iPhone's own share sheet, with the real file) come first. Download is
  only a fallback for when a browser can't do either.
- Copy and Share need a secure (HTTPS) page, so Taildrop publishes itself with `tailscale serve`; plain HTTP is
  the fallback and the PC says how to turn HTTPS on.
- New features follow the same rule; ask before adding any flow that ends in a saved file.

## Always hand back an exe

The owner doesn't build on Windows. After any change to the app, before the final reply:

1. Run the checks (below).
2. Run `tools/build-exe.sh`. It cross-builds the Windows exe on Linux and writes `dist/Taildrop.zip`
   (just `Taildrop.exe` inside). The first run downloads Microsoft's .NET 8 SDK (about a minute); Ubuntu's own
   `dotnet` can't build the WinForms app.
3. Send `dist/Taildrop.zip` to the owner with SendUserFile (display `attach`).

Never commit the exe or the zip: `dist/` is gitignored.

## Checks

```bash
dotnet test Taildrop.Core.Tests
TAILDROP_SAMPLES_DIR=/tmp/samples dotnet test Taildrop.Core.Tests --filter SamplePhotos   # sample photos + fake camera video
dotnet build tools/DevHost && (cd tools/e2e && npm install) && node tools/e2e/phone.e2e.mjs
dotnet test Tracedrop/Tracedrop.Core.Tests                                               # only if Tracedrop/ changed
```

- Rebuild DevHost before the e2e run, or it serves stale phone assets.
- Without the samples step most scan tests fail with ENOENT, and the live camera tests are skipped.
- If Playwright can't find its browser, add `CHROMIUM=/opt/pw-browsers/chromium` (the cloud container's Chromium).
- Ubuntu's `dotnet-sdk-8.0` is enough for the tests; only the exe needs `tools/build-exe.sh`.
- Expect every step to pass.
- The desktop app can't run here, so say what wasn't tried on a real PC.

## Style

- Replies: short, clean bullets.
- Phone page tokens live in `Taildrop.Core/Assets/styles.css`, desktop tokens in `TaildropApp/Theme.cs`; keep both
  themes (light, dark, High Contrast) and WCAG AA contrast.

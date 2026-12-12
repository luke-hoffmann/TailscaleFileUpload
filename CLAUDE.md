# Notes for Claude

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
dotnet build tools/DevHost && (cd tools/e2e && npm install) && node tools/e2e/phone.e2e.mjs
```

- Rebuild DevHost before the e2e run, or it serves stale phone assets.
- If Playwright can't find its browser, add `CHROMIUM=/opt/pw-browsers/chromium` (the cloud container's Chromium).
- Expect every step to pass.
- The desktop app can't run here, so say what wasn't tried on a real PC.

## Style

- Replies: short, clean bullets.
- Phone page tokens live in `Taildrop.Core/Assets/styles.css`, desktop tokens in `TaildropApp/Theme.cs`; keep both
  themes (light, dark, High Contrast) and WCAG AA contrast.

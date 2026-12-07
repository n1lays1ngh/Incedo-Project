# Demo video

Records the Bank Portal demo as an MP4 with Playwright: one personal loan goes from application to approval,
using both AI assistants, with captions and a visible cursor. About 6 minutes. Not part of the app.

```bash
npm install && npx playwright install chromium   # once, from this folder
node record.mjs live                             # or: node record.mjs local
```

- `live` records https://incedoproject.vercel.app with the accounts in `.dev/cloud-credentials.txt`.
- `local` records http://localhost:5173 with the accounts in `.dev/seed-credentials.txt` (start the API and web first).
- The MP4 is written to `.dev/demo-video/` (git-ignored). Encoding needs `ffmpeg` (`brew install ffmpeg`).
- Each run creates a new synthetic loan application and support ticket for `customer@demo.test`.
- If a step fails, the script saves what it recorded so far and a `failure.png` screenshot in the same folder.

# Shutterstock Uploader

WPF + SQLite desktop client for uploading stock photos to Shutterstock via FTPS, managing metadata/tags, and syncing live contributor review statuses via a Tampermonkey/Violentmonkey userscript.

## Features

- **FTPS Uploader & Directory Explorer**: Uploads over explicit TLS to `ftps.shutterstock.com:21`, manual **Connect** button (no auto-connect on startup), collapsible left FTPS folder tree, download, rename, delete, and create folder.
- **First-Run Setup Wizard & Encrypted Credentials**: Prompts for your base photos folder (`Commercial`, `Editorial`, `Scrap`, `Flagged_`, `Accepted`, `Rejected`, `Pending`, `Uploaded`, `Metadata`) and Shutterstock FTPS login. Settings are saved to `appconfig.json`; credentials are encrypted with Windows DPAPI + obfuscation in `credentials.json`.
- **SQLite Tracking & Workflow States**: Tracks `Draft`, `Needs attention`, `Ready to submit`, `Pending review`, `Correction needed`, `Resubmitted`, `Accepted`, `Data licensing only`, `Rejected`, `Scrap`, and `Flagged`.
- **Automatic CSV / Excel Metadata Import**: Reads `.csv` and `.xlsx` files from your `Metadata` folder (`Filename`, `Description`, `Keywords`, `Categories`) and supports Shutterstock-validated **Export CSV** for selected files.
- **Explorer-style Preview & Full Image Viewer**: Cached row thumbnails, row numbers, horizontal touchpad / `Shift + Wheel` scrolling, resizable Details pane with **Copy categories / tags**, and a zoomable full-image viewer.
- **Mixable Tri-State Filters**: Filter by content type, workflow state, categories (`Any` / `All` + exclude `NOT`), and searchable tags (`Any` / `All` + exclude `NOT`).
- **Browser Sync Userscript (`userscript/shutterstock-sync.user.js`)**: Passively captures full untruncated filenames, Shutterstock IDs, statuses, and correction/rejection notes from `submit.shutterstock.com` and syncs to the local app (`http://127.0.0.1:47821/api/sync`).

## Run from Source

Requires **.NET 10 SDK** on Windows:

```powershell
dotnet run --project ShutterstockUploader.csproj
```

## Build Release

```powershell
dotnet publish ShutterstockUploader.csproj -c Release -r win-x64 --self-contained false -o publish
```

## Userscript Setup

1. Install **Tampermonkey** or **Violentmonkey**.
2. Open the app → **Browser sync → Copy Userscript** (or copy `userscript/shutterstock-sync.user.js`).
3. Paste into a new script and save (keep `@run-at document-start`).
4. Refresh your Shutterstock Portfolio tabs — the draggable **Uploader Sync** widget dot will turn green and sync live.

## Local Data Files

Stored under `%LocalAppData%\ShutterstockUploader\`:

- `appconfig.json` — folder paths and preferences
- `credentials.json` — DPAPI-encrypted & obfuscated FTPS login
- `uploader.db` — SQLite database (`uploaded_files`, `upload_logs`, `portfolio_items`, `sync_snapshots`)
- `latest_status.json` — latest synced portfolio snapshot

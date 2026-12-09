---
name: run-mail-archiver
description: Launch Mail-Archiver locally on Windows (dotnet run against the docker-compose.test.yml Postgres) and drive it in headless Chromium - log in, open the main pages, screenshot them, check console errors. Use to run, start or screenshot the app, or to confirm a change works in the real UI.
---

# Run & drive Mail-Archiver locally

Verified on Windows 11 / Git Bash, .NET SDK 10, Docker Desktop, Node 20+.

Local config lives in the gitignored `appsettings.Development.json`: the connection string
to `MailArchiverDev` on port 5433, `DataProtection:KeyPath`, and original-message storage
as files (`RawMessages:Storage=filesystem`, `BasePath=C:\l2\OneDrive\mails`, default
layout `date-sender`: plain `<year>/<account>/<correspondent>/<yyyyMMddHHmmssffff>_<subject>.eml`). If that file is missing, pass the connection string and key path
as the env vars shown in step 2.

## 1. Database (Postgres 17 on 127.0.0.1:5433)

```bash
docker compose -f docker-compose.test.yml up -d postgres
timeout 60 bash -c 'until docker compose -f docker-compose.test.yml exec -T postgres pg_isready -U mailuser -d MailArchiverDev; do sleep 2; done'
```

Two databases: `MailArchiver` belongs to `dotnet test`, `MailArchiverDev` to the running
app (created by `tests/postgres/10-create-dev-db.sql` on first volume init). Do not point
the app at `MailArchiver` - the test fixtures would get picked up by the background sync.
`docker compose -f docker-compose.test.yml down -v` wipes both (admin password resets too).

## 2. App (http://localhost:5179)

Run with the Bash tool, `run_in_background: true` (the two exports are only needed
without `appsettings.Development.json`):

```bash
export ConnectionStrings__DefaultConnection="Host=127.0.0.1;Port=5433;Database=MailArchiverDev;Username=mailuser;Password=masterkey"
export DataProtection__KeyPath="./DataProtection-Keys"
dotnet run --launch-profile http --no-launch-browser > "$SCRATCH/app.log" 2>&1
```

Wait for it (first build + migrations take ~1-2 min), then expect a 302 to the login:

```bash
timeout 240 bash -c 'until curl -s -o /dev/null http://localhost:5179/; do sleep 3; done'
curl -s -o /dev/null -w "%{http_code} -> %{redirect_url}\n" http://localhost:5179/
```

Ready line in the log: `Now listening on: http://localhost:5179`.
The warning `Failed to determine the https port for redirect` is harmless with the http profile.

Stop: kill the process listening on the port (the `dotnet run` wrapper then exits too).
Restarting also resets the in-memory login rate limit.

```powershell
Get-NetTCPConnection -LocalPort 5179 -State Listen | Select -Unique -Expand OwningProcess | % { Stop-Process -Id $_ -Force }
```

## 3. Drive it (headless Chromium via playwright-core)

One-time setup in the scratchpad (1.53 matches the Chromium build already cached in
`%LOCALAPPDATA%\ms-playwright\chromium-1179`; if a different build is cached, pick the
matching playwright-core version or run `npx playwright-core install chromium`):

```bash
mkdir -p "$SCRATCH/pw" && cd "$SCRATCH/pw" && npm init -y >/dev/null && npm i playwright-core@1.53
```

Run the driver:

```bash
NODE_PATH="$SCRATCH/pw/node_modules" node .claude/skills/run-mail-archiver/drive.cjs http://localhost:5179 "$SCRATCH/screens"
```

It prints `status path -> final url title screenshot` per page and the console errors.
Then **look at the PNGs** in `$SCRATCH/screens` with Read. Env knobs:
`MA_PAGES` (comma list **without leading slashes**, default
`,Emails,MailAccounts,Emails/Jobs,Logs,Users`; empty entry = dashboard), `MA_USER`,
`MA_PASS` (bootstrap password), `MA_DEV_PASS`, `MA_SESSION` (cookie file, default
`<outDir>/../ma-session.json`).

For a change on a specific page, set `MA_PAGES=That/Page`, or copy the driver and add
the clicks/fills after login.

## App-specific gotchas (all hit and handled by drive.cjs)

- **Login rate limit: 5 requests per 10 minutes per IP** (`LoginAttempts` policy in
  Program.cs), then everything under `/Auth/Login` redirects to `/Auth/Blocked`. The driver
  saves the session cookie and only logs in when it is invalid. If blocked anyway, restart
  the app (the limiter is in memory) or wait 10 minutes.
- **Git Bash path conversion** turns an env value like `/Emails` into
  `C:/Program Files/Git/Emails`; hence `MA_PAGES` takes paths without the leading slash.
- **Forced password change.** Logging in with the bootstrap password from `appsettings.json`
  (`admin` / `secure123!`) adds a `MustChangePassword` claim; every page redirects to
  `/Users/ChangePassword`. The driver changes it once to `MA_DEV_PASS` (default
  `DevAdmin!2026`; policy: >=10 chars, upper, lower, digit, special) and tries that password
  first on later runs. After the change the session stays signed in and redirects to `/`.
- **Release-notes modal** ("Update: 2611.x", button "Got it!") overlays every page until
  acknowledged; the driver clicks it and waits for the backdrop to go before screenshotting.
- An empty dev DB has 0 accounts/emails - pages render empty states. To see data, add an
  IMAP account against the test dovecot (`docker compose -f docker-compose.test.yml up -d dovecot`,
  host `127.0.0.1`, port 1143, any username) or use the CLI import, whose file path must be
  under `LocalImport:AllowedPaths` (set `LocalImport__AllowedPaths__0`). The CLI needs an
  existing account id; `--import-eml` (a .zip of .eml files) stores the original message,
  `--import-mbox` does not. The CLI runs the import and exits; it was verified with the web
  app stopped (both `dotnet run`s build into the same `bin/`):
  `MSYS_NO_PATHCONV=1 dotnet run --launch-profile http -- --import-eml --file 'C:\path\x.zip' --account-id 1`
- Check that originals are written: `find /c/l2/OneDrive/mails -type f` (plain `.eml`,
  readable with `cat`; old id-layout files are `.eml.gz`, use `gzip -dc`). In the UI,
  Export as EML logs `as its stored original (... storage filesystem)`.
- `--relayout-raw-files [--dry-run]` renames id-layout files; like every CLI command it runs
  before the startup migrations and exits.
- OneDrive marks its folders read-only; the app clears that flag before removing an empty
  folder, so `Remove-Item` on such a folder by hand needs the same.

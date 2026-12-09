// Headless smoke drive of a running Mail-Archiver instance.
// Usage: NODE_PATH=<dir>/node_modules node drive.cjs [baseUrl] [outDir]
// Logs in as the admin (reusing the session cookie saved in <outDir>/../ma-session.json),
// visits the main pages, screenshots each, and prints HTTP status + console errors.
const { chromium } = require('playwright-core');
const path = require('path');
const fs = require('fs');

const base = process.argv[2] || 'http://localhost:5179';
const out = process.argv[3] || path.join(process.cwd(), 'screens');
const sessionFile = process.env.MA_SESSION || path.join(path.dirname(path.resolve(out)), 'ma-session.json');
const user = process.env.MA_USER || 'admin';
const pass = process.env.MA_PASS || 'secure123!';          // bootstrap password (appsettings.json)
const devPass = process.env.MA_DEV_PASS || 'DevAdmin!2026'; // what the forced change sets it to
// Pages without a leading slash too, so Git Bash does not rewrite "/x" into a Windows path.
const pages = (process.env.MA_PAGES || ',Emails,MailAccounts,Emails/Jobs,Logs,Users')
  .split(',').map(p => '/' + p.trim().replace(/^\/+/, ''));

(async () => {
  fs.mkdirSync(out, { recursive: true });
  const browser = await chromium.launch();
  const context = await browser.newContext({
    viewport: { width: 1400, height: 900 },
    storageState: fs.existsSync(sessionFile) ? sessionFile : undefined,
  });
  const page = await context.newPage();
  const errors = [];
  page.on('console', m => { if (m.type() === 'error') errors.push(`[${page.url()}] ${m.text()}`); });
  page.on('pageerror', e => errors.push(`[${page.url()}] pageerror: ${e.message}`));
  page.on('dialog', d => d.accept());
  const fail = async (msg, shot) => {
    await page.screenshot({ path: path.join(out, shot) });
    console.error(msg); process.exitCode = 1; await browser.close();
  };

  // Login is rate limited to 5 requests / 10 min per IP: only log in when the saved session is gone.
  await page.goto(base + '/', { waitUntil: 'networkidle' });
  const loggedIn = () => !/Auth\/(Login|Blocked)/i.test(page.url());
  const login = async pw => {
    await page.goto(base + '/Auth/Login');
    if (/Auth\/Blocked/i.test(page.url())) return false;
    await page.fill('#Username', user);
    await page.fill('#Password', pw);
    await Promise.all([page.waitForNavigation(), page.click('#Password >> xpath=ancestor::form//button[@type="submit"]')]);
    await page.waitForLoadState('networkidle');
    return loggedIn();
  };
  if (!loggedIn()) {
    console.log('no valid session, logging in');
    // Dev password first (set by an earlier run), then the bootstrap password from config.
    if (!(await login(devPass)) && !/Blocked/i.test(page.url())) await login(pass);
  } else {
    console.log('reused saved session');
  }
  if (/Auth\/Blocked/i.test(page.url()))
    return fail('BLOCKED by the login rate limit (5 per 10 min per IP) - wait 10 minutes or restart the app', 'blocked.png');

  if (loggedIn() && /Users\/ChangePassword/i.test(page.url())) {
    // Bootstrap password forces a change before anything else; set the dev password once.
    console.log('forced password change -> setting MA_DEV_PASS');
    await page.fill('#currentPassword', pass);
    await page.fill('#newPassword', devPass);
    await page.fill('#confirmNewPassword', devPass);
    await Promise.all([page.waitForNavigation(), page.click('#changePasswordForm button[type=submit]')]);
    // The app keeps the session after a successful change and redirects home.
  }
  console.log('after login:', page.url());
  if (!loggedIn() || /ChangePassword/i.test(page.url()))
    return fail('LOGIN FAILED', 'login-failed.png');
  await context.storageState({ path: sessionFile });

  const dismissModal = async () => {
    // "Update: <version>" release-notes modal shows until acknowledged.
    const btn = page.locator('.modal.show button:has-text("Got it")');
    if (await btn.isVisible().catch(() => false)) {
      await btn.click();
      await page.locator('.modal-backdrop').waitFor({ state: 'detached' }).catch(() => {});
    }
  };

  for (const p of pages) {
    const resp = await page.goto(base + p, { waitUntil: 'networkidle' });
    await dismissModal();
    const name = (p.replace(/\W+/g, '_').replace(/^_|_$/g, '') || 'home') + '.png';
    await page.screenshot({ path: path.join(out, name), fullPage: false });
    console.log(`${resp ? resp.status() : '???'}  ${p}  -> ${page.url()}  title="${await page.title()}"  ${name}`);
  }
  console.log(errors.length ? 'CONSOLE ERRORS:\n' + errors.join('\n') : 'no console errors');
  await browser.close();
})().catch(e => { console.error(e); process.exit(1); });

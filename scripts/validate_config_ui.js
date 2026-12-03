/**
 * Live admin-UI test for the DiscoJelly configuration page.
 *
 * Drives a real browser (Playwright) against a running Jellyfin instance
 * with the plugin installed and the wizard completed:
 *   - controller module binds (applyConfig + loadStatus ran)
 *   - no M0-M7 milestone markers rendered anywhere
 *   - Save persists across reload (form + server-side config)
 *   - Test Connection returns feedback fast (< 3s) and restores its label
 *   - checkbox round-trip persists
 *
 * Requirements: `npm i playwright && npx playwright install chromium`
 * (run with NODE_PATH=<dir with node_modules> if playwright isn't local)
 * Env overrides: DJ_UI_URL (default http://localhost:18111),
 *   DJ_UI_USER / DJ_UI_PASS (default admin / UI-Test-Pw!),
 *   DJ_UI_TOKEN_FILE (path to a MediaBrowser token for the API cross-check;
 *   the cross-check is skipped when the file is missing).
 */

const { chromium } = require('playwright');
const fs = require('fs');

const BASE = process.env.DJ_UI_URL || 'http://localhost:18111';
const USER = process.env.DJ_UI_USER || 'admin';
const PASS = process.env.DJ_UI_PASS || 'UI-Test-Pw!';
const TOKEN_FILE = process.env.DJ_UI_TOKEN_FILE || '/home/hermes/.hermes/cache/scratch/dj_ui_token.txt';
const SHOT = '/home/hermes/.hermes/cache/scratch/dj-ui-test';

const results = [];
function check(name, ok, detail = '') {
  results.push([!!ok, name]);
  console.log(`  [${ok ? 'PASS' : 'FAIL'}] ${name}${detail ? ' — ' + detail : ''}`);
}

(async () => {
  const browser = await chromium.launch({ headless: true });
  const page = await browser.newPage({ viewport: { width: 1440, height: 1000 } });
  const pageErrors = [];
  page.on('pageerror', e => pageErrors.push(e.stack || String(e)));
  const consoleErrors = [];
  page.on('console', (m) => { if (m.type() === 'error') consoleErrors.push(m.text()); });

  // ---- login (Jellyfin 12 markup: txtManualName / txtManualPassword) ----
  await page.goto(`${BASE}/web/index.html`, { waitUntil: 'domcontentloaded' });
  await page.waitForSelector('#txtManualName', { timeout: 90000 });
  await page.fill('#txtManualName', USER);
  await page.fill('#txtManualPassword', PASS);
  await page.click('button:has-text("Sign In")');
  // Jellyfin 12 keeps the login form in the DOM (hidden); wait for the route.
  await page.waitForFunction(
    () => location.hash.startsWith('#/home'), { timeout: 30000 });
  console.log('logged in:', page.url());

  // ---- open the plugin config page (try Jellyfin 12 hash routes) ----
  let formFound = false;
  for (const route of ['#/configurationpage?name=DiscoJelly',
                       '#!/configurationpage?name=DiscoJelly']) {
    await page.goto(`${BASE}/web/index.html${route}`, { waitUntil: 'domcontentloaded' });
    try {
      await page.waitForSelector('#DiscoJellyConfigForm', { timeout: 8000 });
      formFound = true;
      break;
    } catch { /* try next route */ }
  }
  if (!formFound) {
    const text = await page.textContent('body').catch(() => '');
    throw new Error('config form not found; page text: ' + text.slice(0, 400));
  }
  // let viewshow + async status calls settle
  await page.waitForTimeout(2500);

  // ---- 1. controller actually bound? ----
  // applyConfig sets retention to 12 (the input has NO html default value)
  // and loadStatus/renderStatus fills #BotStatusDetail with "state: ..." —
  // both only happen after the controller is constructed and viewshow fires.
  try {
    await page.waitForFunction(() => {
      const r = document.querySelector('#GamificationRetentionMonths');
      const d = document.querySelector('#BotStatusDetail');
      return !!r && r.value !== '' &&
             !!d && d.textContent.indexOf('state:') >= 0;
    }, { timeout: 20000 });
    check('controller module loaded (applyConfig + loadStatus ran)', true, '');
  } catch (e) {
    const st = await page.evaluate(() => ({
      retention: (document.querySelector('#GamificationRetentionMonths') || {}).value,
      detail: (document.querySelector('#BotStatusDetail') || {}).textContent,
    }));
    check('controller module loaded (applyConfig + loadStatus ran)', false,
      JSON.stringify(st));
  }

  const fatal = pageErrors.filter((e) => /ReferenceError|SyntaxError|TypeError/.test(e));
  check('no fatal page errors on config page', fatal.length === 0,
    fatal.slice(0, 3).join(' | '));

  // ---- 2. no milestone markers rendered ----
  const bodyText = await page.textContent('body');
  const badges = bodyText.match(/—\s*M[0-7](\.\d+)?/g) || [];
  const anyM = bodyText.match(/\bM[0-7](?:\.\d+)?\b/g) || [];
  check('no "— M1" style badges rendered', badges.length === 0, badges.join(','));
  check('no M0-M7 tokens anywhere in rendered text', anyM.length === 0,
    anyM.slice(0, 10).join(','));
  await page.screenshot({ path: `${SHOT}/config-page.png`, fullPage: true });

  // ---- 3. Save persists ----
  // the Gamification section is a collapsed <details> — open it first
  await page.evaluate(() => {
    for (const d of document.querySelectorAll('details')) d.open = true;
  });
  await page.waitForTimeout(300);
  const before = await page.inputValue('#GamificationRetentionMonths');
  const target = before === '9' ? '7' : '9';
  await page.fill('#GamificationRetentionMonths', String(target));
  await page.click('button.button-submit');
  // wait for the save round-trip; capture any toast/dialog that appears
  await page.waitForTimeout(3000);
  const dialogText = await page.evaluate(() => {
    const sel = ['.toast', '.dialog', '.dialogContainer', '#saveToast'];
    for (const s of sel) {
      const el = document.querySelector(s);
      if (el && el.offsetParent !== null && el.textContent.trim()) {
        return s + ': ' + el.textContent.trim();
      }
    }
    return '';
  }).catch(() => '');
  if (dialogText) { await page.keyboard.press('Escape').catch(() => {}); }
  console.log(`save dialog/toast: ${JSON.stringify(dialogText)}`);

  const urlAfterSave = page.url();
  const stayedOnPage = urlAfterSave.includes('configurationpage');
  check('save did not fall back to a full page reload', stayedOnPage, urlAfterSave);

  // reload and verify persistence (the actual complaint)
  await page.reload({ waitUntil: 'domcontentloaded' });
  await page.waitForSelector('#DiscoJellyConfigForm', { timeout: 30000 });
  await page.waitForTimeout(2000);
  const after = await page.inputValue('#GamificationRetentionMonths');
  check('changed value survives Save + reload',
    after === String(target) && after !== before,
    `before=${before} after=${after} target=${target} dialog=${JSON.stringify(dialogText)}`);

  // ---- 4. Test Connection latency ----
  const labelBefore = (await page.textContent('#BotTestConnection')).trim();
  const t0 = Date.now();
  await page.click('#BotTestConnection');
  let feedback = '';
  while (Date.now() - t0 < 15000) {
    feedback = ((await page.textContent('#BotTokenFeedback').catch(() => '')) || '').trim();
    if (feedback) break;
    await page.waitForTimeout(50);
  }
  const elapsed = Date.now() - t0;
  const labelAfter = (await page.textContent('#BotTestConnection')).trim();
  check('Test Connection returns feedback', feedback.length > 0, JSON.stringify(feedback));
  check('Test Connection under 3s', elapsed < 3000, `${elapsed}ms`);
  check('button label restored', labelAfter === labelBefore,
    `before=${JSON.stringify(labelBefore)} after=${JSON.stringify(labelAfter)}`);

  // ---- 5. second field round-trip (checkbox) ----
  await page.evaluate(() => {
    for (const d of document.querySelectorAll('details')) d.open = true;
  });
  await page.waitForTimeout(300);
  const cbBefore = await page.isChecked('#LeaderboardEphemeral');
  // click (not check): emby's custom checkbox needs a toggle even when the
  // box is already in the desired state from a previous run
  await page.click('#LeaderboardEphemeral', { force: true });
  await page.waitForTimeout(200);
  const cbMid = await page.isChecked('#LeaderboardEphemeral');
  check('checkbox toggles in the UI', cbMid !== cbBefore,
    `before=${cbBefore} mid=${cbMid}`);
  await page.click('button.button-submit');
  await page.waitForTimeout(2500);
  await page.reload({ waitUntil: 'domcontentloaded' });
  await page.waitForSelector('#DiscoJellyConfigForm', { timeout: 30000 });
  await page.waitForTimeout(2000);
  const cbAfter = await page.isChecked('#LeaderboardEphemeral');
  check('checkbox persists across save + reload', cbAfter === cbMid,
    `before=${cbBefore} mid=${cbMid} after=${cbAfter}`);

  // ---- issue #101 (A): library checkboxes, not GUID textareas ----
  await page.evaluate(() => {
    for (const d of document.querySelectorAll('details')) d.open = true;
  });
  await page.waitForTimeout(300);
  const oldUi = await page.evaluate(() => ({
    roleTextarea: !!document.querySelector('#RoleLibraryMap'),
    defaultsTextarea: !!document.querySelector('#DefaultLibraryIds'),
  }));
  check('old GUID textareas removed',
    !oldUi.roleTextarea && !oldUi.defaultsTextarea, JSON.stringify(oldUi));

  let firstLibId = '';
  try {
    await page.waitForSelector('#DefaultLibraryLibraries label.emby-checkbox-label',
      { timeout: 15000 });
    const libNames = await page.$$eval('#DefaultLibraryLibraries label',
      els => els.map(e => e.textContent.trim()));
    check('library checkboxes rendered from GET /Library/VirtualFolders',
      libNames.length >= 2 && libNames.every(n => n.length > 0),
      JSON.stringify(libNames));
    const firstSel =
      '#DefaultLibraryLibraries label.emby-checkbox-label:first-of-type input';
    firstLibId = await page.$eval(firstSel,
      el => el.getAttribute('data-lib-id') || '');
    check('checkbox carries its library ItemId',
      /^[0-9a-f]{32}$|^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i
        .test(firstLibId),
      firstLibId);

    if (!(await page.isChecked(firstSel))) {
      await page.click(firstSel, { force: true });
    }
    check('library checkbox can be checked',
      await page.isChecked(firstSel), firstLibId);
  } catch (e) {
    check('library checkboxes rendered from GET /Library/VirtualFolders', false, String(e));
  }

  // ---- issue #101 (C): grant-all toggle round-trip ----
  if (!(await page.isChecked('#GrantAllLibraries'))) {
    await page.click('#GrantAllLibraries', { force: true });
  }
  check('grant-all toggle exists', await page.isChecked('#GrantAllLibraries'));

  // ---- issue #101 (A): role rows render via "+ Add role mapping" ----
  await page.click('#RoleLibraryMapAdd');
  const rowCount = await page.$$eval('#RoleLibraryMapRows > div',
    els => els.length);
  check('role mapping row added by button', rowCount >= 1, `rows=${rowCount}`);

  await page.click('button.button-submit');
  await page.waitForTimeout(2500);
  await page.reload({ waitUntil: 'domcontentloaded' });
  await page.waitForSelector('#DiscoJellyConfigForm', { timeout: 30000 });
  await page.waitForTimeout(2500);
  await page.evaluate(() => {
    for (const d of document.querySelectorAll('details')) d.open = true;
  });
  await page.waitForTimeout(300);
  const persisted = await page.evaluate(() => {
    const first = document.querySelector(
      '#DefaultLibraryLibraries label.emby-checkbox-label:first-of-type input');
    const rows = document.querySelectorAll('#RoleLibraryMapRows > div').length;
    return {
      firstChecked: first ? first.checked : null,
      firstId: first ? first.getAttribute('data-lib-id') : null,
      grantAll: (document.querySelector('#GrantAllLibraries') || {}).checked,
      rows,
    };
  });
  check('library checkbox persists across save + reload',
    persisted.firstChecked === true && persisted.firstId === firstLibId,
    JSON.stringify({ persisted, firstLibId }));
  check('GrantAllLibraries persists across save + reload',
    persisted.grantAll === true, JSON.stringify(persisted));

  // ---- issue #101 (B): linked-accounts admin UI ----
  try {
    await page.waitForSelector('#SsoLinksList', { timeout: 10000 });
    const emptyText = (await page.textContent('#SsoLinksList')).trim();
    check('linked accounts list loads', emptyText.length > 0,
      emptyText.slice(0, 80));
    const optCount = await page.$$eval('#SsoLinkUserSelect option',
      opts => opts.length);
    check('link-user select populated with unlinked users', optCount >= 1,
      `options=${optCount}`);

    await page.fill('#SsoLinkDiscordId', '424242424242424242');
    page.once('dialog', d => d.accept());
    await page.click('#SsoLinkAdd');
    await page.waitForTimeout(1500);
    const linkedText = await page.textContent('#SsoLinksList');
    check('admin Link creates a row', linkedText.includes('424242424242424242'),
      linkedText.slice(0, 140));

    await page.click('#SsoLinksList button');
    await page.waitForTimeout(1500);
    const afterUnlink = await page.textContent('#SsoLinksList');
    check('Unlink removes the row',
      !afterUnlink.includes('424242424242424242'), afterUnlink.slice(0, 140));
  } catch (e) {
    check('linked accounts admin UI', false, String(e));
  }

  await browser.close();

  // ---- issue #101 (D): SSO login button placement (fresh session) ----
  {
    const browser2 = await chromium.launch({ headless: true });
    const ctx2 = await browser2.newContext({ viewport: { width: 1440, height: 1000 } });
    const loginPage = await ctx2.newPage();
    await loginPage.goto(`${BASE}/web/index.html`, { waitUntil: 'domcontentloaded' });
    await loginPage.waitForSelector('#discjelly-sso-button', { timeout: 20000 });
    const btn = await loginPage.evaluate(() => {
      const b = document.getElementById('discjelly-sso-button');
      const form = b.closest('form');
      const signIn = form
        ? form.querySelector('button.button-submit, button[type="submit"]')
        : null;
      return {
        inManualForm: !!form && form.classList.contains('manualLoginForm'),
        afterSignIn: !!signIn && signIn.nextElementSibling === b,
        width: Math.round(b.getBoundingClientRect().width),
        signInWidth: signIn ? Math.round(signIn.getBoundingClientRect().width) : 0,
        pageWidth: Math.round(document.body.getBoundingClientRect().width),
        y: Math.round(b.getBoundingClientRect().y),
        signInY: signIn ? Math.round(signIn.getBoundingClientRect().y) : -1,
      };
    });
    check('SSO button lives inside the manual login form',
      btn.inManualForm, JSON.stringify(btn));
    check('SSO button is the Sign In button\'s next sibling',
      btn.afterSignIn, JSON.stringify(btn));
    check('SSO button matches Sign In width (not full-page)',
      Math.abs(btn.width - btn.signInWidth) < 8 &&
      btn.width < btn.pageWidth * 0.8,
      `btn=${btn.width} signIn=${btn.signInWidth} page=${btn.pageWidth}`);
    check('SSO button sits directly below Sign In',
      btn.y > btn.signInY && btn.y - btn.signInY < 200,
      `signInY=${btn.signInY} btnY=${btn.y}`);
    await loginPage.screenshot({ path: `${SHOT}/login-page.png`, fullPage: true });
    await browser2.close();
  }

  // ---- 6. server-side cross-check ----
  let token = '';
  try { token = fs.readFileSync(TOKEN_FILE, 'utf8').trim(); } catch (e) {}
  if (!token) {
    console.log('skipping server-side cross-check: no token file at ' + TOKEN_FILE);
  } else {
  const guid = '08c29809-f890-463d-8f6b-bcfc6a8216b3';
  const res = await fetch(`${BASE}/Plugins/${guid}/Configuration`, {
    headers: { Authorization: `MediaBrowser Token="${token}", Client="t", Device="t", DeviceId="t", Version="1.0.0"` },
  });
  const cfg = await res.json();
  check('server-side config shows saved retention',
    Number(cfg.GamificationRetentionMonths) === Number(target),
    `got ${cfg.GamificationRetentionMonths}, want ${target}`);
  check('server-side config shows checkbox saved',
    cfg.LeaderboardEphemeral === cbMid,
    `got ${cfg.LeaderboardEphemeral}, want ${cbMid}`);
  check('server-side config shows GrantAllLibraries saved',
    cfg.GrantAllLibraries === true, `got ${cfg.GrantAllLibraries}`);
  check('server-side config shows first library in DefaultLibraryIds',
    Array.isArray(cfg.DefaultLibraryIds) &&
    cfg.DefaultLibraryIds.some(id => String(id).toLowerCase() === (firstLibId || '').toLowerCase()),
    `got ${JSON.stringify(cfg.DefaultLibraryIds)}, firstLibId=${firstLibId}`);
  }

  const failed = results.filter(([ok]) => !ok);
  console.log(`\n== UI test: ${results.length - failed.length}/${results.length} passed ==`);
  if (failed.length) {
    console.log('failed:');
    for (const [, n] of failed) console.log('  - ' + n);
    if (pageErrors.length) console.log('pageErrors:', pageErrors.slice(0, 5));
    if (consoleErrors.length) console.log('consoleErrors:', consoleErrors.slice(0, 5));
  }
  process.exit(failed.length ? 1 : 0);
})().catch((e) => { console.error('FATAL', e); process.exit(2); });

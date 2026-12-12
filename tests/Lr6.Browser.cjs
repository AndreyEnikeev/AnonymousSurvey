// Optional integration evidence. Credentials arrive on stdin and are never saved.
const { chromium } = require('playwright');
const path = require('node:path');
(async () => {
  let input = '';
  for await (const chunk of process.stdin) input += chunk;
  const { directory, user, password, survey, text, file } = JSON.parse(input);
  const origin = 'https://localhost:18187';
  const browser = await chromium.launch({ channel: 'msedge', headless: true });
  try {
    const page = await browser.newPage({ ignoreHTTPSErrors: true, viewport: {width: 1320, height: 900} });
    await page.route('**/*', route => {
      const host = new URL(route.request().url()).origin;
      return host === origin || host === 'https://cdn.jsdelivr.net' ? route.continue() : route.abort();
    });
    await page.goto(origin + '/Account/Login');
    await page.locator('[name=Login]').fill(user);
    await page.locator('[name=Password]').fill(password);
    await Promise.all([page.waitForURL(url => !url.pathname.includes('/Account/Login')), page.locator('form button[type=submit]').last().click()]);
    if (text) {
      await page.goto(origin + '/Student/Survey/' + survey);
      await page.locator('input[type=radio][value="4"]').check();
      await page.locator('textarea').fill(text);
    } else {
      await page.goto(origin + '/Teacher/Reports');
      await page.getByText('Положительные', {exact:false}).first().waitFor();
    }
    await page.screenshot({path: path.join(directory,file), fullPage:true});
    if (text) {
      await Promise.all([page.waitForURL('**/Student/Surveys*'), page.locator('button[type=submit]').filter({hasText:'Отправить анкету'}).click()]);
      if (await page.locator('textarea').count()) throw new Error('Review submission was not accepted');
    }
  } finally { await browser.close(); }
})().catch(err => {console.error(err.message); process.exitCode = 1;});

// Run from operations-backend. Only the isolated Compose database is modified.
import { execFileSync } from 'node:child_process';
import { randomUUID } from 'node:crypto';
import { createRequire } from 'node:module';
import { resolve, join } from 'node:path';
import { pathToFileURL } from 'node:url';
import { setTimeout as wait } from 'node:timers/promises';
import assert from 'node:assert/strict';

const root = process.cwd();
const sites = resolve(process.argv[2] || '../../../react');
const project = 'opscheck' + randomUUID().slice(0, 8);
const servers = [];
const composeEnv = {
  ...process.env, API_PORT: '15890',
  MSSQL_SA_PASSWORD: 'Sql!9' + randomUUID(), DEMO_PASSWORD: 'Demo!9' + randomUUID()
};
const compose = (...args) => execFileSync('docker', ['compose', '-f', 'compose.yaml', '-p', project, ...args],
  { cwd: root, env: composeEnv, encoding: 'utf8', stdio: ['ignore', 'pipe', 'inherit'] });
const sql = query => compose('exec', '-T', 'sql', 'sh', '-c',
  'SQLCMDPASSWORD="$MSSQL_SA_PASSWORD" /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -C -d OperationsDemo -b -h -1 -W -Q "$1"',
  'sql', 'SET NOCOUNT ON; ' + query).trim();

async function serve(site, port) {
  const dir = join(sites, 'react-operations-' + site);
  const require = createRequire(join(dir, 'package.json'));
  const { createServer } = await import(pathToFileURL(require.resolve('vite')));
  process.chdir(dir);
  try {
    const server = await createServer({ root: dir, server: { host: '127.0.0.1', port, strictPort: true } });
    servers.push(server);
    await server.listen();
  } finally {
    process.chdir(root);
  }
  return 'https://127.0.0.1:' + port;
}

if (!process.env.OPERATIONS_DEV_TLS_PFX) throw Error('Provide an absolute path to a local development PFX');
process.env.VITE_OPERATIONS_API = 'true';
process.env.VITE_OPERATIONS_PROXY_TARGET = 'http://127.0.0.1:15890';
const { chromium, expect } = createRequire(join(sites, 'react-operations-manager/package.json'))('@playwright/test');
let browser;
try {
  compose('up', '--build', '-d');
  const manager = await serve('manager', 15901);
  const client = await serve('client', 15902);
  await wait(2000);
  for (let i = 0; i < 60; i++) {
    if (await fetch(process.env.VITE_OPERATIONS_PROXY_TARGET + '/health/ready').then(r => r.ok).catch(() => false)) break;
    if (i === 59) throw Error('API did not become ready');
    await wait(1000);
  }
  browser = await chromium.launch();
  async function login(url, account) {
    const page = await browser.newPage({ ignoreHTTPSErrors: true, locale: 'en-US' });
    page.setDefaultTimeout(15000);
    page.on('pageerror', error => console.warn(error.message));
    await page.goto(url);
    await page.locator('#account').fill(account);
    await page.locator('#passcode').fill(composeEnv.DEMO_PASSWORD);
    await page.locator('button[type=submit]').click();
    return page;
  }
  const pages = await Promise.all(['reviewer1','reviewer2'].map(name => login(manager + '/reviews', name)));
  const pending = page => page.getByRole('link', {name: /Pending reviews/}).locator('strong');
  const overview = await login(manager + '/overview', 'reviewer1');
  await expect(pending(overview)).toHaveText('7');
  compose('stop', 'worker');
  for (const page of pages) {
    await page.getByRole('button', { name: 'Approve R-1001', exact: true }).click();
    await expect(page.getByText('Simulate decision failure')).toHaveCount(0);
  }
  const results = await Promise.all(pages.map(async page => {
    const response = page.waitForResponse(r => r.url().endsWith('/R-1001/decision'));
    await page.getByRole('button', { name: 'Confirm decision', exact: true }).click();
    return (await response).status();
  }));
  assert.deepEqual(results.slice().sort(), [200,409]);
  await expect(pages[results.indexOf(409)].getByRole('alert')).toContainText('already been decided');
  for (const page of pages) await expect(page.getByText('Approve R-1001', {exact:true})).toHaveCount(0);
  const member = await login(client + '/notifications?mode=demo', 'member2');
  await expect(member.getByText('Your case R-1001 was approved.')).toHaveCount(1);
  await expect(member.getByText('Demo state')).toHaveCount(0);
  await overview.reload();
  await expect(pending(overview)).toHaveText('7');
  const id = sql("SELECT Id FROM OutboxEvents WHERE ReviewCaseId='R-1001' AND ProcessedAt IS NULL");
  assert.match(id, /^[0-9a-f-]{36}$/i);
  console.log('Decision 200/409, one member notification, pending summary 7, event', id);
  compose('start', 'worker');
  await expect(pending(overview)).toHaveText('6', {timeout:20000});
  sql("UPDATE OutboxEvents SET ProcessedAt=NULL WHERE Id='" + id + "'");
  await expect.poll(() => sql('SELECT COUNT(*) FROM OutboxEvents WHERE ProcessedAt IS NOT NULL'),
    {timeout:10000}).toBe('1');
  assert.equal(sql('SELECT COUNT(*) FROM ProcessedEvents'), '1');
  assert.equal(sql("SELECT COUNT(*) FROM ReviewCases WHERE Status='pending'"), '6');
  assert.equal(sql('SELECT PendingReviewCount FROM DashboardSummary'), '6');
  await member.reload();
  await expect(member.getByText('Your case R-1001 was approved.')).toHaveCount(1);
  console.log('Worker recovered, replay deduplicated, summary 6, actual 6, one receipt and one notification.');
} finally {
  await browser?.close();
  await Promise.all(servers.map(server => server.close()));
  compose('down', '-v');
}

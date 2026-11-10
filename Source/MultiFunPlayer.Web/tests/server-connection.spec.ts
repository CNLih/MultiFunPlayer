import { expect, test } from '@playwright/test';

test('shows connection failure instead of demo resources and allows retry', async ({ page }) => {
  let requests = 0;
  await page.route('**/api/v1/capabilities', async route => {
    requests++;
    await route.fulfill({ status: 503, contentType: 'application/json', body: '{}' });
  });
  await page.goto('/');
  await expect(page.getByRole('heading', { name: 'Unable to load server data' })).toBeVisible();
  await expect(page.getByText('Local demo mode', { exact: true })).toHaveCount(0);
  await expect(page.locator('.app-shell')).toHaveCount(0);
  await page.getByRole('button', { name: 'Retry connection' }).click();
  await expect.poll(() => requests).toBe(2);
  await expect(page.getByRole('heading', { name: 'Unable to load server data' })).toBeVisible();
});

test('keeps pending server initialization separate from explicit demo mode', async ({ page }) => {
  let finishRequest!: () => void;
  const pending = new Promise<void>(resolve => { finishRequest = resolve; });
  await page.route('**/api/v1/capabilities', async route => {
    await pending;
    await route.fulfill({ status: 503, contentType: 'application/json', body: '{}' });
  });
  await page.goto('/', { waitUntil: 'domcontentloaded' });
  await expect(page.getByRole('heading', { name: 'Connecting to server' })).toBeVisible();
  await expect(page.getByText('Local demo mode', { exact: true })).toHaveCount(0);
  finishRequest();
  await expect(page.getByRole('heading', { name: 'Unable to load server data' })).toBeVisible();
  await page.goto('/?demo=1');
  await expect(page.getByText('Local demo mode', { exact: true })).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Runtime dashboard' })).toBeVisible();
});

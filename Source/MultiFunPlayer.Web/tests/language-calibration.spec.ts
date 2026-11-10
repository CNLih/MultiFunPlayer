import { expect, test } from '@playwright/test';

test('keeps navigation and the selected route usable across language changes', async ({ page }) => {
  await page.goto('/?demo=1#settings');
  await expect(page.locator('.nav-item')).toHaveCount(6);
  await expect(page.getByRole('heading', { name: 'Axis settings', exact: true })).toBeVisible();

  const language = page.locator('[data-action="toggle-language"]');
  await language.click();
  await expect(language).toContainText('English');
  await expect(page.locator('.nav-item[data-route="settings"]')).toContainText('设备轴向配置');
  await expect(page.locator('[data-axis-model-enable]')).toContainText('启用 3D 机械模型');
  await page.locator('.nav-item[data-route="scripts"]').click();
  await expect(page.locator('.nav-item[data-route="scripts"]')).toHaveAttribute('aria-current', 'page');
  await expect(page.getByRole('heading', { name: 'Scripts', exact: true })).toBeVisible();

  await page.reload();
  await expect(language).toContainText('English');
  await expect(page.locator('.nav-item')).toHaveCount(6);
  await language.click();
  await expect(language).toContainText('简体中文');
  await expect(page.locator('.nav-item[data-route="scripts"]')).toContainText('Scripts');
});

test('applies calibration results through the store and renders translated buttons', async ({ page }) => {
  const errors: string[] = [];
  page.on('pageerror', error => errors.push(error.message));
  await page.goto('/?demo=1#settings');
  await page.locator('[data-axis-wizard-open]').click();
  await expect(page.locator('[data-axis-wizard-preset="6axes"]')).toHaveText('Standard 6 axes');
  await page.locator('[data-axis-wizard-start-calibration]').click();
  for (let index = 0; index < 6; index++) {
    await page.locator('[data-axis-wizard-set="min,0.2"]').click();
    await page.locator('[data-axis-wizard-next="min"]').click();
    await page.locator('[data-axis-wizard-set="max,1.0"]').click();
    await page.locator('[data-axis-wizard-next="max"]').click();
  }
  await expect(page.locator('[data-axis-wizard-save="apply"]')).not.toContainText('{t(');
  await page.locator('[data-axis-wizard-save="apply"]').click();
  await expect(page.getByText('Calibrated axis configuration applied & saved!', { exact: true })).toBeVisible();
  await expect(page.getByLabel('L0 minimum', { exact: true })).toHaveValue('0.2');
  await page.locator('.nav-item[data-route="outputs"]').click();
  await page.locator('.nav-item[data-route="settings"]').click();
  await expect(page.getByLabel('L0 minimum', { exact: true })).toHaveValue('0.2');
  expect(errors).toEqual([]);
});

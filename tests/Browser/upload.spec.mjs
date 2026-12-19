import { test, expect } from '@playwright/test';
import { readFile } from 'node:fs/promises';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import AdmZip from 'adm-zip';
import { startHost } from './host.mjs';
import { verifyPrint } from './jpeg-evidence.mjs';

const fixtures = new URL('../Fixtures/', import.meta.url);
const manifest = JSON.parse(await readFile(new URL('manifest.json', fixtures), 'utf8'));
const pathFor = (name) => fileURLToPath(new URL('files/' + name, fixtures));
const picker = (page) => page.getByLabel('Choose files');
const button = (page, name) => page.getByRole('button', { name, exact: true });
const namesOnPage = (page) => page.locator('.label-list .filename');
const previews = (page) => page.getByRole('img', { name: /^Preview of file/ });
const clear = (page) => button(page, 'Clear batch').click();
const ordinal = (i) => String(i).padStart(2, '0');
let host;

test.beforeEach(async ({ page }) => {
  host = await startHost();
  await page.goto(host.url);
});

test.afterEach(async () => {
  await host?.stop();
});

async function drop(page, names) {
  const files = await Promise.all(
    names.map(async (name) => ({
      name,
      bytes: [...(await readFile(pathFor(name)))],
    })),
  );
  const dataTransfer = await page.evaluateHandle((items) => {
    const data = new DataTransfer();
    for (const item of items) {
      data.items.add(new File([new Uint8Array(item.bytes)], item.name));
    }
    return data;
  }, files);
  try {
    await page.locator('.upload-zone').dispatchEvent('dragover', { dataTransfer });
    await page.locator('.upload-zone').dispatchEvent('drop', { dataTransfer });
  } finally {
    await dataTransfer.dispose();
  }
}

async function keyboardChoose(page, files) {
  const choice = page.waitForEvent('filechooser');
  await picker(page).focus();
  await expect(picker(page)).toBeFocused();
  await picker(page).press('Space');
  const chooser = await choice;
  expect(chooser.isMultiple()).toBe(true);
  await chooser.setFiles(files);
}

async function download(page, name, expectedName) {
  const pending = page.waitForEvent('download');
  await button(page, name).click();
  const result = await pending;
  expect(result.suggestedFilename()).toBe(expectedName);
  return readFile(await result.path());
}

async function previewReady(image) {
  await image.scrollIntoViewIfNeeded();
  await expect.poll(() => image.evaluate((element) => element.naturalWidth)).toBe(1200);
}

test('keyboard upload prints ordered JPEGs and byte-identical ZIP entries for mixed supported and rejected files', async ({
  page,
}) => {
  const sources = [
    'near-edge.png',
    'white-strip.jpg',
    'sideways-letter.pdf',
    'transparent-edge.gif',
    'animated.gif',
    'mixed-pages.pdf',
    'three-labels.png',
    'rotated-small.png',
    'password-required.pdf',
    'corrupt.pdf',
    'corrupt.png',
    'unsupported.png',
    'empty.jpg',
  ];
  const labels = sources.flatMap((name, fileIndex) =>
    manifest.files
      .find((file) => file.file === name)
      .pages.flatMap((page) =>
        page.labels.map((label) => ({
          label,
          fileName:
            'file-' +
            ordinal(fileIndex + 1) +
            '-page-' +
            ordinal(page.pageNumber) +
            '-label-' +
            ordinal(label.labelNumber) +
            '.jpg',
        })),
      ),
  );

  await keyboardChoose(page, sources.map(pathFor));
  await expect(
    page.getByRole('list', { name: 'Files in this batch' }).getByRole('listitem'),
  ).toHaveCount(sources.length);
  await expect(page.locator('.batch')).toContainText(/partial/i);
  await expect(button(page, 'Download ZIP')).toBeVisible();
  const fileRows = page.getByRole('list', { name: 'Files in this batch' }).getByRole('listitem');
  const rejected = [
    [4, /Animated GIFs are unsupported/],
    [8, /PDF is encrypted/],
    [9, /PDF could not be read/],
    [10, /image could not be decoded/],
    [11, /Upload a PDF, PNG, JPEG, or static GIF/],
    [12, /This file is empty/],
  ];
  for (const [index, diagnostic] of rejected) {
    await expect(fileRows.nth(index)).toContainText(diagnostic);
  }
  await expect(fileRows.nth(5)).toContainText(/Page 2 · No complete label was found/);
  await expect(namesOnPage(page)).toHaveText(labels.map(({ fileName }) => fileName));
  const zip = new AdmZip(await download(page, 'Download ZIP', 'ups-labels.zip'));
  expect(zip.getEntries().map((entry) => entry.entryName)).toEqual(
    labels.map(({ fileName }) => fileName),
  );

  for (const [index, { label, fileName }] of labels.entries()) {
    await previewReady(previews(page).nth(index));
    const card = page.locator('.label-list .label').nth(index);
    await expect(card.getByText(/Low resolution/)).toHaveCount(label.lowResolution ? 1 : 0);
    const jpeg = await download(page, 'Download ' + fileName, fileName);
    expect(zip.getEntry(fileName).getData().equals(jpeg)).toBe(true);
    verifyPrint(jpeg, label, fileName);
  }

  const evidence = process.env.UPS_BROWSER_EVIDENCE_DIR;
  if (evidence) {
    for (const [index, name] of ['near-edge', 'white-strip', 'sideways-letter'].entries()) {
      await page
        .locator('.label-list .label')
        .nth(index)
        .screenshot({ path: join(evidence, 'browser-checks-preview-' + name + '.png') });
    }
    await page
      .locator('.batch')
      .screenshot({ path: join(evidence, 'browser-checks-mixed-batch.png') });
  }

  await clear(page);
  await expect(previews(page)).toHaveCount(0);
  await expect(picker(page)).toBeEnabled();
});

test('drop refuses a busy selection, preserves a cancelled replacement and supports empty results', async ({
  page,
}) => {
  let release;
  const submitted = new Promise((resolve) => {
    release = resolve;
  });
  // Hold the first real upload request at the browser while the UI is busy.
  await page.route(
    '**/api/batches',
    async (route) => {
      await submitted;
      await route.continue();
    },
    { times: 1 },
  );
  try {
    await drop(page, ['near-edge.png']);
    await expect(picker(page)).toBeDisabled();
    await drop(page, ['white-strip.jpg']);
    await expect(page.getByText(/batch is still active/i)).toBeVisible();
  } finally {
    release();
  }

  await expect(button(page, 'Download ZIP')).toBeVisible();
  await drop(page, ['blank.png']);
  await expect(page.getByRole('heading', { name: 'Replace this batch?' })).toBeVisible();
  await button(page, 'Keep current batch').click();
  await expect(namesOnPage(page)).toHaveText(['file-01-page-01-label-01.jpg']);
  await drop(page, ['blank.png']);
  await button(page, 'Replace batch').click();
  await expect(page.getByText(/No labels were produced/)).toBeVisible();
  await expect(button(page, 'Download ZIP')).toHaveCount(0);
  await expect(page.locator('.file-list')).toContainText(/no .*label/i);
  await clear(page);
  await expect(picker(page)).toBeEnabled();
});

test('same-tab reload reconnects, offline status recovers, and restart discards private batch state', async ({
  page,
  context,
}) => {
  const response = page.waitForResponse(
    (result) =>
      result.request().method() === 'POST' && new URL(result.url()).pathname === '/api/batches',
  );
  await drop(page, ['white-strip.jpg']);
  const { batchId } = await (await response).json();
  await expect(button(page, 'Download ZIP')).toBeVisible();
  await previewReady(previews(page).first());
  const secondTab = await context.newPage();
  await secondTab.goto(host.url);
  await expect(secondTab.getByLabel('Choose files')).toBeEnabled();
  await expect(previews(secondTab)).toHaveCount(0);
  const status = await secondTab.request.get(host.url + '/api/batches/' + batchId);
  expect(status.status()).toBe(404);
  const unauthorizedDownload = await secondTab.request.get(
    host.url + '/api/batches/' + batchId + '/archive',
  );
  expect(unauthorizedDownload.status()).toBe(404);
  await secondTab.close();

  await page.reload();
  await previewReady(previews(page).first());
  await context.setOffline(true);
  try {
    await expect(page.getByRole('heading', { name: 'Connection interrupted' })).toBeVisible();
    await expect(previews(page)).toHaveCount(0);
    await expect(button(page, 'Download ZIP')).toHaveCount(0);
  } finally {
    await context.setOffline(false);
  }
  await button(page, 'Reconnect').click();
  await previewReady(previews(page).first());
  await expect(button(page, 'Download ZIP')).toBeVisible();

  const port = Number(new URL(host.url).port);
  await host.stop();
  host = await startHost(port);
  await page.reload();
  await expect(page.getByText(/batch is no longer available/)).toBeVisible();
  await expect(previews(page)).toHaveCount(0);
  await expect(picker(page)).toBeEnabled();
});

test('picker rejects over-count selections and submits the exact file-count boundary', async ({
  page,
}) => {
  const repeated = Array(21).fill(pathFor('blank.png'));
  await picker(page).setInputFiles(repeated);
  await expect(page.getByText(/Choose 20 files or fewer/)).toBeVisible();
  await expect(page.getByRole('heading', { name: 'Batch progress' })).toHaveCount(0);
  await picker(page).setInputFiles(repeated.slice(0, 20));
  await expect(
    page.getByRole('list', { name: 'Files in this batch' }).getByRole('listitem'),
  ).toHaveCount(20);
  await expect(page.getByText(/No labels were produced/)).toBeVisible();
  await expect(button(page, 'Download ZIP')).toHaveCount(0);
  await clear(page);
});

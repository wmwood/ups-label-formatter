import { ComponentFixture, TestBed } from '@angular/core/testing';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import {
  BatchApi,
  BatchApiError,
  BatchSnapshot,
  LabelResult,
  selectionLimits,
} from '../batches/batch-api';
import { Upload } from './upload';

const storageKey = 'ups-label-formatter.batch';
const reference = { batchId: 'synthetic-batch', accessToken: 'synthetic-secret' };
const replacementReference = { batchId: 'second-batch', accessToken: 'second-secret' };
const higherLabel: LabelResult = {
  labelId: 'label-two',
  fileNumber: 3,
  pageNumber: 2,
  labelNumber: 1,
  fileName: 'file-03-page-02-label-01.jpg',
  lowResolution: false,
};
const earlierLabel: LabelResult = {
  labelId: 'label-one',
  fileNumber: 1,
  pageNumber: 1,
  labelNumber: 1,
  fileName: 'file-01-page-01-label-01.jpg',
  lowResolution: true,
};

function snapshot(overrides: Partial<BatchSnapshot> = {}): BatchSnapshot {
  return {
    batchId: reference.batchId,
    state: 'Partial',
    files: [
      { fileNumber: 1, state: 'Completed', pagesProcessed: 1, pages: [] },
      {
        fileNumber: 2,
        state: 'Failed',
        pagesProcessed: 1,
        pages: [
          {
            pageNumber: 1,
            diagnostics: [
              { code: 'Clipped', message: 'Upload a scan that contains the full label.' },
            ],
          },
        ],
      },
      { fileNumber: 3, state: 'Completed', pagesProcessed: 2, pages: [] },
    ],
    labels: [higherLabel, earlierLabel],
    archiveAvailable: true,
    ...overrides,
  };
}

function file(size = 1, name = 'synthetic.pdf'): File {
  const result = new File(['x'], name);
  Object.defineProperty(result, 'size', { value: size });
  return result;
}

function mockApi() {
  return {
    start: vi.fn<BatchApi['start']>().mockResolvedValue(reference),
    status: vi.fn<BatchApi['status']>().mockResolvedValue(snapshot()),
    label: vi.fn<BatchApi['label']>().mockResolvedValue(new Blob(['synthetic-jpeg'])),
    archive: vi.fn<BatchApi['archive']>().mockResolvedValue(new Blob(['synthetic-zip'])),
    clear: vi.fn<BatchApi['clear']>().mockResolvedValue(undefined),
  };
}

describe('Upload and results', () => {
  let fixture: ComponentFixture<Upload> | undefined;
  let api: ReturnType<typeof mockApi>;
  let createUrl: ReturnType<typeof vi.fn<(blob: Blob) => string>>;
  let revokeUrl: ReturnType<typeof vi.fn<(url: string) => void>>;
  let root: HTMLElement;

  beforeEach(() => {
    sessionStorage.clear();
    api = mockApi();
    let urls = 0;
    createUrl = vi.fn(() => 'blob:mock/' + ++urls);
    revokeUrl = vi.fn();
    vi.stubGlobal(
      'URL',
      class extends URL {
        static override createObjectURL = createUrl;
        static override revokeObjectURL = revokeUrl;
      },
    );
    TestBed.configureTestingModule({
      imports: [Upload],
      providers: [{ provide: BatchApi, useValue: api }],
    });
  });

  afterEach(() => {
    fixture?.destroy();
    fixture = undefined;
    vi.useRealTimers();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    sessionStorage.clear();
  });

  async function render(): Promise<void> {
    fixture = TestBed.createComponent(Upload);
    root = fixture.nativeElement;
    await refresh();
  }

  async function refresh(): Promise<void> {
    await fixture!.whenStable();
    fixture!.detectChanges();
  }

  function picker(): HTMLInputElement {
    return root.querySelector<HTMLInputElement>('input[type=file]')!;
  }

  function pick(files: readonly File[]): void {
    Object.defineProperty(picker(), 'files', { configurable: true, value: files });
    picker().dispatchEvent(new Event('change', { bubbles: true }));
  }

  function drop(files: readonly File[]): void {
    const event = new Event('drop', { bubbles: true, cancelable: true });
    Object.defineProperty(event, 'dataTransfer', { value: { files } });
    root.querySelector('.upload-zone')!.dispatchEvent(event);
    expect(event.defaultPrevented).toBe(true);
  }

  function button(name: string): HTMLButtonElement | undefined {
    return Array.from(root.querySelectorAll('button')).find(
      (item) => (item.getAttribute('aria-label') ?? item.textContent?.trim()) === name,
    );
  }

  function restore(): void {
    sessionStorage.setItem(storageKey, JSON.stringify(reference));
  }

  it('provides a focusable native multiple picker and immediately submits its selection', async () => {
    await render();
    expect(picker().multiple).toBe(true);
    expect(picker().getAttribute('aria-label')).toBe('Choose files');
    expect(picker().tabIndex).toBe(0);
    const first = file(1, 'synthetic.pdf');
    const second = file(1, 'synthetic.png');
    pick([first, second]);
    await refresh();

    expect(api.start).toHaveBeenCalledExactlyOnceWith([first, second], expect.any(AbortSignal));
    expect(api.status).toHaveBeenCalledExactlyOnceWith(reference, expect.any(AbortSignal));
    expect(JSON.parse(sessionStorage.getItem(storageKey)!)).toEqual(reference);
    expect(root.textContent).not.toContain(reference.accessToken);
    expect(root.querySelector('a')).toBeNull();
  });

  it('updates progress and refuses a second drop while one batch is running', async () => {
    api.status.mockResolvedValue(
      snapshot({ state: 'Running', labels: [], archiveAvailable: false }),
    );
    const first = file();
    await render();
    drop([first]);
    await refresh();

    expect(root.textContent).toContain('Processing');
    expect(root.textContent).toContain('1 page inspected');
    expect(picker().disabled).toBe(true);
    drop([file()]);
    await refresh();
    expect(api.start).toHaveBeenCalledExactlyOnceWith([first], expect.any(AbortSignal));
    expect(root.textContent).toContain('A batch is still active.');
  });

  it('rejects counts over 20 and totals over 100 MiB before upload', async () => {
    await render();
    pick(Array.from({ length: 21 }, () => file()));
    await refresh();
    expect(root.textContent).toContain('Choose 20 files or fewer');
    drop([file(selectionLimits.totalFileBytes + 1)]);
    await refresh();
    expect(root.textContent).toContain('100 MiB or less');
    expect(api.start).not.toHaveBeenCalled();
  });

  it('accepts exactly 20 files and 100 MiB with a file at the individual boundary', async () => {
    await render();
    const boundary = [
      ...Array.from({ length: 4 }, () => file(selectionLimits.fileBytes)),
      file(selectionLimits.fileBytes - 15),
      ...Array.from({ length: 15 }, () => file()),
    ];
    pick(boundary);
    await refresh();
    expect(api.start).toHaveBeenCalledExactlyOnceWith(boundary, expect.any(AbortSignal));
    expect(root.textContent).not.toContain('Over the individual size limit');
  });

  it('flags oversized files pending the authoritative skip while retaining the selection order', async () => {
    api.status.mockResolvedValue(
      snapshot({ state: 'Running', labels: [], archiveAvailable: false }),
    );
    await render();
    const files = [file(), file(selectionLimits.fileBytes + 1), file()];
    drop(files);
    await refresh();
    expect(api.start).toHaveBeenCalledExactlyOnceWith(files, expect.any(AbortSignal));
    expect(root.textContent).toContain('Over the individual size limit: file 2.');
  });

  it('shows mixed outcomes, ordered previews, warnings and authenticated download actions', async () => {
    restore();
    await render();
    expect(root.textContent).toContain('Partial success');
    expect(root.textContent).toContain('Page 1 · Upload a scan that contains the full label.');
    expect(root.textContent).toContain('Low resolution.');
    expect(Array.from(root.querySelectorAll('.filename')).map((item) => item.textContent)).toEqual([
      earlierLabel.fileName,
      higherLabel.fileName,
    ]);
    expect(root.querySelectorAll('img')).toHaveLength(2);

    const downloads: { filename: string; href: string }[] = [];
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (
      this: HTMLAnchorElement,
    ) {
      downloads.push({ filename: this.download, href: this.href });
    });
    button('Download ' + earlierLabel.fileName)!.click();
    button('Download ZIP')!.click();
    await refresh();

    expect(api.label).toHaveBeenLastCalledWith(
      reference,
      earlierLabel.labelId,
      expect.any(AbortSignal),
    );
    expect(api.archive).toHaveBeenCalledExactlyOnceWith(reference, expect.any(AbortSignal));
    expect(downloads.map(({ filename }) => filename)).toEqual([
      earlierLabel.fileName,
      'ups-labels.zip',
    ]);
    expect(
      downloads.every(
        ({ href }) => href.startsWith('blob:') && !href.includes(reference.accessToken),
      ),
    ).toBe(true);
  });

  it('keeps a batch when replacement is cancelled and clears before starting a confirmed replacement', async () => {
    restore();
    await render();
    const next = file();
    pick([next]);
    await refresh();
    expect(button('Replace batch')).toBeDefined();
    expect(api.start).not.toHaveBeenCalled();
    button('Keep current batch')!.click();
    await refresh();
    expect(api.clear).not.toHaveBeenCalled();
    expect(root.querySelectorAll('img')).toHaveLength(2);

    api.start.mockResolvedValueOnce(replacementReference);
    api.status.mockResolvedValueOnce(
      snapshot({ batchId: replacementReference.batchId, state: 'Queued', labels: [] }),
    );
    drop([next]);
    await refresh();
    button('Replace batch')!.click();
    await refresh();
    expect(api.clear).toHaveBeenCalledExactlyOnceWith(reference, expect.any(AbortSignal));
    expect(api.clear.mock.invocationCallOrder[0]).toBeLessThan(
      api.start.mock.invocationCallOrder[0],
    );
    expect(api.start).toHaveBeenCalledExactlyOnceWith([next], expect.any(AbortSignal));
    expect(JSON.parse(sessionStorage.getItem(storageKey)!)).toEqual(replacementReference);
    expect(revokeUrl).toHaveBeenCalledTimes(2);
    expect(root.querySelectorAll('img')).toHaveLength(0);
  });

  it('retains current results when a confirmed replacement cannot clear them', async () => {
    restore();
    await render();
    api.clear.mockRejectedValueOnce(new TypeError('offline'));
    pick([file()]);
    await refresh();
    button('Replace batch')!.click();
    await refresh();

    expect(api.start).not.toHaveBeenCalled();
    expect(root.textContent).toContain('The batch could not be cleared.');
    expect(JSON.parse(sessionStorage.getItem(storageKey)!)).toEqual(reference);
    expect(root.querySelectorAll('img')).toHaveLength(2);
  });

  it('reconnects a restored batch after a polling interruption and keeps processing errors distinct', async () => {
    restore();
    api.status.mockRejectedValueOnce(new TypeError('offline'));
    await render();
    expect(root.textContent).toContain('Connection interrupted');
    expect(picker().disabled).toBe(true);
    expect(sessionStorage.getItem(storageKey)).toBeTruthy();
    button('Reconnect')!.click();
    await refresh();
    expect(api.status).toHaveBeenNthCalledWith(2, reference, expect.any(AbortSignal));
    expect(root.textContent).not.toContain('Connection interrupted');
    expect(root.textContent).toContain('Partial success');
  });

  async function advancePolling(milliseconds: number): Promise<void> {
    await vi.advanceTimersByTimeAsync(milliseconds);
    fixture!.detectChanges();
  }

  async function renderWithPollingTimers(): Promise<void> {
    vi.useFakeTimers();
    fixture = TestBed.createComponent(Upload);
    root = fixture.nativeElement;
    await advancePolling(0);
  }

  it('automatically purges a batch that becomes unavailable after a failed terminal poll', async () => {
    restore();
    api.status
      .mockResolvedValueOnce(snapshot())
      .mockRejectedValueOnce(new TypeError('offline'))
      .mockRejectedValueOnce(new BatchApiError(404));
    await renderWithPollingTimers();
    expect(root.querySelectorAll('img')).toHaveLength(2);

    await advancePolling(15_000);
    expect(revokeUrl).toHaveBeenCalledTimes(2);
    expect(root.querySelectorAll('img')).toHaveLength(0);
    expect(button('Download ZIP')).toBeUndefined();
    expect(button('Download ' + earlierLabel.fileName)).toBeUndefined();
    expect(root.textContent).toContain('Batch progress');
    expect(button('Reconnect')).toBeDefined();
    expect(sessionStorage.getItem(storageKey)).toBeTruthy();

    await advancePolling(1_000);
    expect(api.status).toHaveBeenCalledTimes(3);
    expect(root.textContent).toContain('This batch is no longer available.');
    expect(sessionStorage.getItem(storageKey)).toBeNull();
    expect(root.querySelectorAll('img')).toHaveLength(0);
    expect(picker().disabled).toBe(false);
    await advancePolling(30_000);
    expect(api.status).toHaveBeenCalledTimes(3);
  });

  it('backs off failed polls and restores fresh previews when status succeeds again', async () => {
    restore();
    api.status
      .mockResolvedValueOnce(snapshot())
      .mockRejectedValueOnce(new TypeError('offline'))
      .mockRejectedValueOnce(new TypeError('still offline'));
    await renderWithPollingTimers();

    const originalUrls = Array.from(root.querySelectorAll('img')).map((image) => image.src);
    expect(originalUrls).toHaveLength(2);
    await advancePolling(15_000);
    await advancePolling(1_000);
    expect(api.status).toHaveBeenCalledTimes(3);
    expect(root.textContent).toContain('Connection interrupted');
    expect(root.querySelectorAll('img')).toHaveLength(0);

    await advancePolling(1_999);
    expect(api.status).toHaveBeenCalledTimes(3);
    await advancePolling(1);
    expect(api.status).toHaveBeenCalledTimes(4);
    expect(root.textContent).not.toContain('Connection interrupted');
    expect(button('Download ZIP')).toBeDefined();
    const newUrls = Array.from(root.querySelectorAll('img')).map((image) => image.src);
    expect(newUrls).toHaveLength(2);
    expect(newUrls.every((url) => !originalUrls.includes(url))).toBe(true);
    expect(revokeUrl).toHaveBeenCalledTimes(2);
  });

  it('discards in-flight result bytes when status can no longer be confirmed', async () => {
    restore();
    let resolvePreview!: (blob: Blob) => void;
    api.label
      .mockResolvedValueOnce(new Blob(['ready']))
      .mockImplementationOnce(() => new Promise((resolve) => (resolvePreview = resolve)));
    api.status.mockResolvedValueOnce(snapshot()).mockRejectedValueOnce(new TypeError('offline'));
    await renderWithPollingTimers();

    expect(root.querySelectorAll('img')).toHaveLength(1);
    const previewSignal = api.label.mock.calls[1][2];
    await advancePolling(15_000);
    resolvePreview(new Blob(['stale']));
    await advancePolling(0);

    expect(previewSignal?.aborted).toBe(true);
    expect(createUrl).toHaveBeenCalledTimes(1);
    expect(revokeUrl).toHaveBeenCalledTimes(1);
    expect(root.querySelectorAll('img')).toHaveLength(0);
  });

  it('clears completed batches and revokes their preview URLs', async () => {
    restore();
    await render();
    expect(createUrl).toHaveBeenCalledTimes(2);
    button('Clear batch')!.click();
    await refresh();
    expect(api.clear).toHaveBeenCalledExactlyOnceWith(reference, expect.any(AbortSignal));
    expect(revokeUrl).toHaveBeenCalledTimes(2);
    expect(root.querySelectorAll('img')).toHaveLength(0);
    expect(sessionStorage.getItem(storageKey)).toBeNull();
    expect(picker().disabled).toBe(false);
  });

  it('ignores a byte response that arrives after clearing the batch', async () => {
    restore();
    let resolvePreview!: (blob: Blob) => void;
    api.label.mockImplementationOnce(() => new Promise((resolve) => (resolvePreview = resolve)));
    await render();
    const previewSignal = api.label.mock.calls[0][2];
    button('Clear batch')!.click();
    await refresh();
    resolvePreview(new Blob(['stale']));
    await refresh();

    expect(previewSignal?.aborted).toBe(true);
    expect(createUrl).not.toHaveBeenCalled();
    expect(root.querySelector('img')).toBeNull();
  });

  it('discards the expired batch on a missing status after a download fails', async () => {
    restore();
    await render();
    api.archive.mockRejectedValueOnce(new BatchApiError(404));
    api.status.mockRejectedValueOnce(new BatchApiError(404));
    button('Download ZIP')!.click();
    await refresh();

    expect(root.textContent).toContain('This batch is no longer available.');
    expect(sessionStorage.getItem(storageKey)).toBeNull();
    expect(revokeUrl).toHaveBeenCalledTimes(2);
    expect(picker().disabled).toBe(false);
  });

  it('offers retry after a download failure while keeping other results available', async () => {
    restore();
    await render();
    api.label.mockRejectedValueOnce(new TypeError('offline'));
    button('Download ' + earlierLabel.fileName)!.click();
    await refresh();
    expect(root.textContent).toContain('The download could not be saved. Try again.');
    expect(button('Download ' + earlierLabel.fileName)?.disabled).toBe(false);
    expect(root.querySelectorAll('img')).toHaveLength(2);
  });

  it('never offers a ZIP for an empty terminal batch', async () => {
    restore();
    api.status.mockResolvedValueOnce(
      snapshot({ state: 'Failed', labels: [], archiveAvailable: true }),
    );
    await render();
    expect(root.textContent).toContain('No labels were produced.');
    expect(button('Download ZIP')).toBeUndefined();
    expect(api.archive).not.toHaveBeenCalled();
    expect(picker().disabled).toBe(false);
  });
});

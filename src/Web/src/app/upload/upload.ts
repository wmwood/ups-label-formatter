import { Component, computed, inject, OnDestroy, signal } from '@angular/core';
import {
  BatchApi,
  BatchApiError,
  BatchReference,
  BatchSnapshot,
  BatchState,
  LabelResult,
  selectionLimits,
} from '../batches/batch-api';

const storageKey = 'ups-label-formatter.batch';
const retryInterval = 1_000;
const terminalInterval = 15_000;

const stateLabels: Record<BatchState, string> = {
  Queued: 'Queued',
  Running: 'Processing',
  Completed: 'Complete',
  Partial: 'Partial success',
  Failed: 'Failed',
};

function isTerminal(state: BatchState): boolean {
  return state === 'Completed' || state === 'Partial' || state === 'Failed';
}

function isUnavailable(error: unknown): boolean {
  return error instanceof BatchApiError && error.status === 404;
}

@Component({
  selector: 'app-upload',
  templateUrl: './upload.html',
  styleUrl: './upload.css',
})
export class Upload implements OnDestroy {
  private readonly api = inject(BatchApi);
  protected readonly stateLabels = stateLabels;
  protected readonly batch = signal<BatchSnapshot | null>(null);
  protected readonly loading = signal(false);
  protected readonly editing = signal(false);
  protected readonly dragging = signal(false);
  protected readonly connectionLost = signal(false);
  protected readonly pollPending = signal(false);
  protected readonly message = signal('');
  protected readonly oversized = signal<readonly number[]>([]);
  protected readonly replacement = signal<readonly File[] | null>(null);
  protected readonly previewUrls = signal<ReadonlyMap<string, string>>(new Map());
  protected readonly previewFailures = signal<ReadonlySet<string>>(new Set());
  protected readonly downloading = signal<ReadonlySet<string>>(new Set());

  protected readonly finished = computed(() => {
    const batch = this.batch();
    return batch !== null && isTerminal(batch.state);
  });
  protected readonly busy = computed(
    () => this.loading() || this.editing() || (this.batch() !== null && !this.finished()),
  );
  protected readonly labels = computed(() =>
    [...(this.batch()?.labels ?? [])].sort(
      (a, b) =>
        a.fileNumber - b.fileNumber || a.pageNumber - b.pageNumber || a.labelNumber - b.labelNumber,
    ),
  );

  private reference: BatchReference | null = null;
  private activity = new AbortController();
  private pollTimer: ReturnType<typeof setTimeout> | undefined;
  private fetchingPreviews = false;
  private retryDelay = retryInterval;
  private dragDepth = 0;

  constructor() {
    this.reference = this.restoreReference();
    if (this.reference) {
      this.loading.set(true);
      void this.poll();
    }
  }

  ngOnDestroy(): void {
    this.stopActivity();
    this.releasePreviews();
  }

  protected pick(input: HTMLInputElement): void {
    const files = Array.from(input.files ?? []);
    input.value = '';
    this.select(files);
  }

  protected dragEnter(event: DragEvent): void {
    event.preventDefault();
    if (event.dataTransfer?.types.includes('Files')) {
      this.dragDepth++;
      this.dragging.set(true);
    }
  }

  protected dragOver(event: DragEvent): void {
    event.preventDefault();
    if (event.dataTransfer) {
      event.dataTransfer.dropEffect = this.busy() ? 'none' : 'copy';
    }
  }

  protected dragLeave(event: DragEvent): void {
    event.preventDefault();
    this.dragDepth = Math.max(0, this.dragDepth - 1);
    this.dragging.set(this.dragDepth > 0);
  }

  protected drop(event: DragEvent): void {
    event.preventDefault();
    this.dragDepth = 0;
    this.dragging.set(false);
    this.select(Array.from(event.dataTransfer?.files ?? []));
  }

  protected async confirmReplacement(): Promise<void> {
    const replacement = this.replacement();
    if (!replacement || this.editing()) return;

    this.replacement.set(null);
    if (await this.removeCurrent()) {
      await this.start(replacement);
    }
  }

  protected cancelReplacement(): void {
    this.replacement.set(null);
  }

  protected async clear(): Promise<void> {
    if (this.finished() && !this.editing()) {
      await this.removeCurrent();
    }
  }

  protected reconnect(): void {
    if (!this.reference || this.pollPending() || this.editing()) return;

    clearTimeout(this.pollTimer);
    void this.poll();
  }

  protected retryPreview(labelId: string): void {
    this.previewFailures.update((failures) => {
      const next = new Set(failures);
      next.delete(labelId);
      return next;
    });
    void this.fetchPreviews();
  }

  protected async download(label?: LabelResult): Promise<void> {
    const batch = this.reference;
    const archiveKey = 'archive';
    const key = label?.labelId ?? archiveKey;
    if (!batch || this.editing() || this.connectionLost() || this.downloading().has(key)) return;
    if (!label && (!this.finished() || !this.batch()?.archiveAvailable || !this.labels().length)) {
      return;
    }

    const signal = this.activity.signal;
    this.message.set('');
    this.downloading.update((pending) => new Set(pending).add(key));
    try {
      const blob = label
        ? await this.api.label(batch, label.labelId, signal)
        : await this.api.archive(batch, signal);
      if (signal.aborted) return;

      this.saveBlob(blob, label?.fileName ?? 'ups-labels.zip');
    } catch (error) {
      if (signal.aborted) return;

      this.message.set('The download could not be saved. Try again.');
      if (isUnavailable(error)) this.reconnect();
    } finally {
      if (!signal.aborted) {
        this.downloading.update((pending) => {
          const next = new Set(pending);
          next.delete(key);
          return next;
        });
      }
    }
  }

  private select(files: readonly File[]): void {
    if (files.length === 0 || this.replacement()) return;
    if (this.busy()) {
      this.message.set('A batch is still active. Wait for it to finish before adding more files.');
      return;
    }
    if (files.length > selectionLimits.files) {
      this.message.set('Choose 20 files or fewer per batch.');
      return;
    }
    const totalBytes = files.reduce((total, file) => total + file.size, 0);
    if (totalBytes > selectionLimits.totalFileBytes) {
      this.message.set('Choose files totaling 100 MiB or less per batch.');
      return;
    }
    this.message.set('');
    if (this.reference) {
      this.replacement.set(files);
      return;
    }
    void this.start(files);
  }

  private async start(files: readonly File[]): Promise<void> {
    this.message.set('');
    this.loading.set(true);
    this.oversized.set(
      files.flatMap((file, index) => (file.size > selectionLimits.fileBytes ? [index + 1] : [])),
    );
    // The server receives the full selection so it can enforce limits and retain all file positions.
    const signal = this.activity.signal;
    try {
      const batch = await this.api.start(files, signal);
      if (signal.aborted) return;

      this.reference = batch;
      this.persistReference(batch);
      void this.poll();
    } catch (error) {
      if (signal.aborted) return;

      this.oversized.set([]);
      this.loading.set(false);
      this.message.set(
        error instanceof BatchApiError && (error.status === 400 || error.status === 413)
          ? 'The server rejected that selection. Check the file count and sizes, then try again.'
          : 'The upload could not be confirmed. Check your connection and try again.',
      );
    }
  }

  private async poll(): Promise<void> {
    const reference = this.reference;
    if (!reference || this.pollPending()) return;

    const signal = this.activity.signal;
    this.pollPending.set(true);
    try {
      const batch = await this.api.status(reference, signal);
      if (signal.aborted) return;

      this.batch.set(batch);
      this.retryDelay = retryInterval;
      this.connectionLost.set(false);
      this.loading.set(false);
      void this.fetchPreviews();
      this.schedulePoll(isTerminal(batch.state) ? terminalInterval : retryInterval);
    } catch (error) {
      if (signal.aborted) return;

      if (isUnavailable(error)) {
        this.reset('This batch is no longer available. Add files to start a new batch.');
        return;
      }
      if (!this.connectionLost()) {
        this.connectionLost.set(true);
        this.cancelBatchRequests();
        this.releasePreviews();
      }
      this.schedulePoll(this.retryDelay);
      this.retryDelay = Math.min(this.retryDelay * 2, terminalInterval);
    } finally {
      if (!signal.aborted) this.pollPending.set(false);
    }
  }

  private schedulePoll(delay: number): void {
    clearTimeout(this.pollTimer);
    this.pollTimer = setTimeout(() => void this.poll(), delay);
  }

  private async fetchPreviews(): Promise<void> {
    const reference = this.reference;
    if (!reference || this.fetchingPreviews || this.editing() || this.connectionLost()) return;

    const signal = this.activity.signal;
    this.fetchingPreviews = true;
    try {
      for (const label of this.labels()) {
        if (this.previewUrls().has(label.labelId) || this.previewFailures().has(label.labelId)) {
          continue;
        }
        try {
          const blob = await this.api.label(reference, label.labelId, signal);
          if (signal.aborted) return;

          this.previewUrls.update((urls) =>
            new Map(urls).set(label.labelId, URL.createObjectURL(blob)),
          );
        } catch (error) {
          if (signal.aborted) return;

          this.previewFailures.update((failures) => new Set(failures).add(label.labelId));
          if (isUnavailable(error)) {
            // A single missing result may not indicate that the full batch has expired.
            this.reconnect();
            break;
          }
        }
      }
    } finally {
      if (!signal.aborted) this.fetchingPreviews = false;
    }
  }

  private async removeCurrent(): Promise<boolean> {
    const reference = this.reference;
    if (!reference) return true;

    this.editing.set(true);
    this.cancelBatchRequests();
    const signal = this.activity.signal;
    try {
      await this.api.clear(reference, signal);
    } catch (error) {
      if (signal.aborted) return false;
      if (!isUnavailable(error)) {
        this.editing.set(false);
        this.message.set('The batch could not be cleared. Check your connection and try again.');
        void this.poll();
        return false;
      }
    }
    if (signal.aborted) return false;

    this.reset('Batch cleared. You can add more files.');
    return true;
  }

  private reset(message: string): void {
    this.cancelBatchRequests();
    this.reference = null;
    this.persistReference(null);
    this.batch.set(null);
    this.loading.set(false);
    this.editing.set(false);
    this.connectionLost.set(false);
    this.retryDelay = retryInterval;
    this.oversized.set([]);
    this.replacement.set(null);
    this.releasePreviews();
    this.message.set(message);
  }

  private releasePreviews(): void {
    for (const url of this.previewUrls().values()) {
      URL.revokeObjectURL(url);
    }
    this.previewUrls.set(new Map());
    this.previewFailures.set(new Set());
  }

  private cancelBatchRequests(): void {
    this.stopActivity();
    this.activity = new AbortController();
    this.pollPending.set(false);
    this.fetchingPreviews = false;
    this.downloading.set(new Set());
  }

  private stopActivity(): void {
    this.activity.abort();
    clearTimeout(this.pollTimer);
  }

  private restoreReference(): BatchReference | null {
    try {
      const value = JSON.parse(sessionStorage.getItem(storageKey) ?? 'null');
      if (typeof value?.batchId === 'string' && typeof value?.accessToken === 'string') {
        return { batchId: value.batchId, accessToken: value.accessToken };
      }
    } catch {
      // Storage can be blocked by the browser. The active page still works without it.
    }
    return null;
  }

  private persistReference(reference: BatchReference | null): void {
    try {
      if (reference) {
        sessionStorage.setItem(
          storageKey,
          JSON.stringify({ batchId: reference.batchId, accessToken: reference.accessToken }),
        );
      } else {
        sessionStorage.removeItem(storageKey);
      }
    } catch {
      // Retain the in-memory reference when browser storage is unavailable.
    }
  }

  private saveBlob(blob: Blob, filename: string): void {
    const objectUrls = URL;
    const url = objectUrls.createObjectURL(blob);
    const link = document.createElement('a');
    link.href = url;
    link.download = filename;
    document.body.append(link);
    try {
      link.click();
    } finally {
      link.remove();
      setTimeout(() => objectUrls.revokeObjectURL(url), 1_000);
    }
  }
}

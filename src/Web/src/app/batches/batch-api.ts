import { Injectable } from '@angular/core';

const batchRoute = '/api/batches';
const accessHeader = 'X-Batch-Access';

export const selectionLimits = {
  files: 20,
  fileBytes: 20 * 1024 * 1024,
  totalFileBytes: 100 * 1024 * 1024,
} as const;

export type BatchState = 'Queued' | 'Running' | 'Completed' | 'Partial' | 'Failed';

export interface BatchReference {
  readonly batchId: string;
  readonly accessToken: string;
}

export interface Diagnostic {
  readonly code: string;
  readonly message: string;
}

export interface BatchSnapshot {
  readonly batchId: string;
  readonly state: BatchState;
  readonly files: readonly FileOutcome[];
  readonly labels: readonly LabelResult[];
  readonly archiveAvailable: boolean;
  readonly diagnostic?: Diagnostic | null;
}

export interface FileOutcome {
  readonly fileNumber: number;
  readonly state: BatchState;
  readonly pagesProcessed: number;
  readonly pages: readonly PageOutcome[];
  readonly diagnostic?: Diagnostic | null;
}

export interface PageOutcome {
  readonly pageNumber: number;
  readonly diagnostics: readonly Diagnostic[];
}

export interface LabelResult {
  readonly labelId: string;
  readonly fileNumber: number;
  readonly pageNumber: number;
  readonly labelNumber: number;
  readonly fileName: string;
  readonly lowResolution: boolean;
}

export class BatchApiError extends Error {
  constructor(readonly status: number) {
    super(`Batch request returned HTTP ${status}`);
  }
}

@Injectable({ providedIn: 'root' })
export class BatchApi {
  async start(files: readonly File[], signal?: AbortSignal): Promise<BatchReference> {
    const body = new FormData();
    for (const file of files) {
      body.append('files', file);
    }

    const response = await this.request(batchRoute, { method: 'POST', body, signal });
    return response.json();
  }

  async status(batch: BatchReference, signal?: AbortSignal): Promise<BatchSnapshot> {
    const response = await this.forBatch(batch, '', { signal });
    return response.json();
  }

  async label(batch: BatchReference, labelId: string, signal?: AbortSignal): Promise<Blob> {
    const response = await this.forBatch(batch, `/labels/${encodeURIComponent(labelId)}`, {
      signal,
    });
    return response.blob();
  }

  async archive(batch: BatchReference, signal?: AbortSignal): Promise<Blob> {
    const response = await this.forBatch(batch, '/archive', { signal });
    return response.blob();
  }

  async clear(batch: BatchReference, signal?: AbortSignal): Promise<void> {
    await this.forBatch(batch, '', { method: 'DELETE', signal });
  }

  private forBatch(batch: BatchReference, suffix: string, init: RequestInit): Promise<Response> {
    const path = `${batchRoute}/${encodeURIComponent(batch.batchId)}${suffix}`;
    return this.request(path, { ...init, headers: { [accessHeader]: batch.accessToken } });
  }

  private async request(path: string, init: RequestInit): Promise<Response> {
    const response = await fetch(path, { ...init, cache: 'no-store' });
    if (!response.ok) {
      throw new BatchApiError(response.status);
    }
    return response;
  }
}

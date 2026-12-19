import { afterEach, describe, expect, it, vi } from 'vitest';
import { BatchApi } from './batch-api';

describe('BatchApi', () => {
  const batch = { batchId: 'ref/synthetic', accessToken: 'synthetic-secret' };

  afterEach(() => vi.unstubAllGlobals());

  it('keeps upload order in the multipart request', async () => {
    const fetch = vi.fn<typeof globalThis.fetch>().mockResolvedValue(Response.json(batch));
    vi.stubGlobal('fetch', fetch);
    const first = new File(['first'], 'one.jpg');
    const second = new File(['second'], 'two.pdf');

    await expect(new BatchApi().start([first, second])).resolves.toEqual(batch);

    const [[path, request]] = fetch.mock.calls;
    expect(path).toBe('/api/batches');
    expect(request?.method).toBe('POST');
    expect((request?.body as FormData).getAll('files')).toEqual([first, second]);
  });

  it('authenticates the byte request in a header and keeps the secret out of the URL', async () => {
    const fetch = vi.fn<typeof globalThis.fetch>().mockResolvedValue(new Response('jpeg'));
    vi.stubGlobal('fetch', fetch);

    await expect((await new BatchApi().label(batch, 'label/one')).text()).resolves.toBe('jpeg');

    expect(fetch).toHaveBeenCalledWith('/api/batches/ref%2Fsynthetic/labels/label%2Fone', {
      cache: 'no-store',
      headers: { 'X-Batch-Access': batch.accessToken },
      signal: undefined,
    });
  });

  it('exposes expired or unavailable batches as HTTP 404', async () => {
    vi.stubGlobal('fetch', vi.fn().mockResolvedValue(new Response(null, { status: 404 })));

    await expect(new BatchApi().status(batch)).rejects.toMatchObject({ status: 404 });
  });
});

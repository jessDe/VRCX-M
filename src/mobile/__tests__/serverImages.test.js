import { expect, test, vi } from 'vitest';
import { createServerImageLoader, installServerImages } from '../serverImages';

test('Docker mode blocks direct images and shares native requests without changing recycled rows', async () => {
    let done;
    const url = 'https://api.vrchat.cloud/api/1/image/file_1/1/128';
    const call = vi.fn(() => new Promise((resolve) => (done = resolve)));
    const load = installServerImages(call);
    const policy = document.head.querySelector('meta[http-equiv="Content-Security-Policy"]');
    expect(policy.content).toContain('img-src');
    expect(policy.content).not.toContain('https:');
    const first = new Image();
    const second = document.createElement('img');
    first.src = url;
    second.setAttribute('src', url);
    const preview = load(url);
    expect(first.hasAttribute('src')).toBe(false);
    expect(second.hasAttribute('src')).toBe(false);
    expect(call).toHaveBeenCalledExactlyOnceWith('serverImage', url);
    first.src = 'data:image/png;base64,AAAA';
    done('data:image/png;base64,AABB');
    await expect(preview).resolves.toEqual('data:image/png;base64,AABB');
    await vi.waitFor(() => expect(second.src).toEqual('data:image/png;base64,AABB'));
    expect(first.src).toBe('data:image/png;base64,AAAA');
});

test('scrolling reuses images without a timer, isolates WebViews and retries failed requests', async () => {
    const url = 'https://assets.vrchat.com/preview.png';
    const call = vi
        .fn()
        .mockResolvedValueOnce('data:image/png;base64,AAAA')
        .mockResolvedValueOnce('data:image/png;base64,BBBB')
        .mockRejectedValueOnce(new Error('offline'))
        .mockResolvedValueOnce('data:image/png;base64,CCCC');
    vi.useFakeTimers();
    try {
        const first = createServerImageLoader(call);
        const second = createServerImageLoader(call);
        expect(await first(url)).toBe('data:image/png;base64,AAAA');
        expect(await second(url)).toBe('data:image/png;base64,BBBB');
        expect(await first(url)).toBe('data:image/png;base64,AAAA');
        vi.advanceTimersByTime(86400000);
        expect(await first(url + '#preview')).toBe('data:image/png;base64,AAAA');
        await expect(first(url + '?size=512')).rejects.toThrow('offline');
        expect(await first(url + '?size=512')).toBe('data:image/png;base64,CCCC');
        expect(call).toHaveBeenCalledTimes(4);
    } finally {
        vi.useRealTimers();
    }
});

test('only a new image that exceeds the scroll budget evicts the least recently used entry', async () => {
    const data = (size) => 'data:image/png;base64,'.padEnd(size, 'A');
    const half = 6 * 1024 * 1024;
    const call = vi.fn(async (_, url) => data(url === 'huge' ? 2 * half + 1 : half));
    const load = createServerImageLoader(call);
    await load('a');
    await load('b');
    await load('huge');
    await load('a');
    await load('c');
    await load('a');
    await load('b');
    expect(call.mock.calls.map(([, url]) => url)).toEqual(['a', 'b', 'huge', 'c', 'b']);
});

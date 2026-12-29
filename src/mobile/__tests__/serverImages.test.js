import { expect, test, vi } from 'vitest';
import { installServerImages } from '../serverImages';

test('Docker mode blocks direct images and shares native requests without changing recycled rows', async () => {
    let done;
    const url = 'https://api.vrchat.cloud/api/1/image/file_1/1/128';
    const call = vi.fn(() => new Promise((resolve) => (done = resolve)));
    installServerImages(call);
    const policy = document.head.querySelector('meta[http-equiv="Content-Security-Policy"]');
    expect(policy.content).toContain('img-src');
    expect(policy.content).not.toContain('https:');
    const first = new Image();
    const second = document.createElement('img');
    first.src = url;
    second.setAttribute('src', url);
    expect(first.hasAttribute('src')).toBe(false);
    expect(second.hasAttribute('src')).toBe(false);
    expect(call).toHaveBeenCalledExactlyOnceWith('serverImage', url);
    first.src = 'data:image/png;base64,AAAA';
    done('data:image/png;base64,AABB');
    await vi.waitFor(() => expect(second.src).toEqual('data:image/png;base64,AABB'));
    expect(first.src).toBe('data:image/png;base64,AAAA');
});

import { afterEach, expect, test, vi } from 'vitest';

import { watchState } from '@/services/watchState';
import { install } from '../platform';

function bridge(send, account = 'usr_test') {
    install(send, account);
    return (path, method = 'GET') =>
        window.interopApi.callDotNetMethod('WebApi', 'Execute', [
            { url: 'https://api.vrchat.cloud/api/1/' + path, method }
        ]);
}

afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
    watchState.isLoggedIn = watchState.isFriendsLoaded = false;
    delete window.vrcxMobile;
    delete window.interopApi;
});

test('a Docker outage during mobile startup retries the same config read without signing out', async () => {
    vi.useFakeTimers();
    const send = vi.fn().mockResolvedValue({ Item1: 403 });
    const result = bridge(send)('config');
    for (const delay of [2000, 4000, 8000, 16000, 30000, 30000]) {
        const attempts = send.mock.calls.length;
        await vi.advanceTimersByTimeAsync(delay - 1);
        expect(send).toHaveBeenCalledTimes(attempts);
        await vi.advanceTimersByTimeAsync(1);
        expect(send).toHaveBeenCalledTimes(attempts + 1);
    }
    send.mockResolvedValue({ Item1: 200 });
    await vi.advanceTimersByTimeAsync(30000);
    await expect(result).resolves.toEqual({ Item1: 200 });
    for (const attempt of send.mock.calls) expect(attempt).toEqual(send.mock.calls[0]);
    expect(send.mock.calls[0][0]).toBe('request');
    expect(send.mock.calls[0][1].dockerStartup).toBe(true);
});

test('initial friends paging can recover from a suspended bridge and a temporary Docker error', async () => {
    vi.useFakeTimers();
    watchState.isLoggedIn = true;
    const hidden = vi.spyOn(document, 'hidden', 'get').mockReturnValue(true);
    const send = vi
        .fn()
        .mockRejectedValueOnce(new Error('timeout'))
        .mockResolvedValueOnce({ Item1: 503 })
        .mockResolvedValueOnce({ Item1: 200 });
    const result = bridge(send)('auth/user/friends?n=50&offset=100');
    await vi.advanceTimersByTimeAsync(60000);
    expect(send).toHaveBeenCalledTimes(1);
    hidden.mockReturnValue(false);
    document.dispatchEvent(new Event('visibilitychange'));
    await vi.advanceTimersByTimeAsync(4000);
    await expect(result).resolves.toEqual({ Item1: 200 });
    expect(send).toHaveBeenCalledTimes(3);
    expect(send.mock.calls[2]).toEqual(send.mock.calls[0]);
});

test('automatic startup retries exclude actions, unrelated reads, standalone and already-loaded screens', async () => {
    const error = { Item1: 503 };
    const send = vi.fn().mockResolvedValue(error);
    const execute = bridge(send);
    await expect(execute('auth/user/friends', 'POST')).resolves.toBe(error);
    await expect(execute('worlds')).resolves.toBe(error);
    await expect(bridge(send, null)('config')).resolves.toBe(error);
    watchState.isLoggedIn = watchState.isFriendsLoaded = true;
    const live = bridge(send);
    await expect(live('config')).resolves.toBe(error);
    await expect(live('auth/user/friends')).resolves.toBe(error);
    expect(send).toHaveBeenCalledTimes(5);
    for (const [, options] of send.mock.calls) expect(options.dockerStartup).toBeUndefined();
});

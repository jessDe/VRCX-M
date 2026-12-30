import { expect, test, vi } from 'vitest';

vi.mock('@/app.js', () => ({ appReady: Promise.resolve() }));
vi.mock('@/services/database', () => ({ database: {} }));
vi.mock('@/coordinators/memoCoordinator', () => ({ getAllUserMemos: vi.fn() }));

import { database } from '@/services/database';
import { initMemos } from '../memos';
import { appStorage } from '../platform';
import { getLocalizedStrings } from '@/localization';

test('desktop requests preserve optional SQL fields and match out-of-order replies', async () => {
    const send = vi.fn((raw) => {
        if (raw === 'ready') return;
        const { method, id } = JSON.parse(raw);
        if (method === 'serverAccount') reply(id, null);
    });
    window.HybridWebView = { SendRawMessage: send };
    const reply = (id, value) =>
        window.dispatchEvent(
            new CustomEvent('HybridWebViewMessageReceived', {
                detail: { message: JSON.stringify({ id, value }) }
            })
        );
    await import('../boot');
    expect(send).toHaveBeenCalledWith('ready');
    await window.startVrcx('test');
    const invoke = window.interopApi.callDotNetMethod;
    const insert = invoke('SQLite', 'ExecuteNonQuery', ['INSERT', { '@image_url': undefined, '@seen': 0 }]);
    const select = invoke('SQLite', 'Execute', ['SELECT', null]);
    const [first, second] = send.mock.calls.slice(2).map(([text]) => JSON.parse(text));
    expect(first.args[1]).toEqual({ '@image_url': null, '@seen': 0 });
    reply(second.id, [[42]]);
    reply(first.id, 1);
    expect(await select).toEqual([[42]]);
    expect(await insert).toBe(1);
    expect(await invoke('WebApi', 'GetCookies', [])).toBe('');
    expect(send).toHaveBeenCalledTimes(4);
    const usage = invoke('AppApiElectron', 'GetImageCacheUsage', []);
    const change = invoke('AppApiElectron', 'SetImageCacheLimit', [0]);
    const [read, write] = send.mock.calls.slice(-2).map(([text]) => JSON.parse(text));
    expect(read).toMatchObject({ method: 'imageCache', args: [] });
    expect(write).toMatchObject({ method: 'imageCache', args: [0] });
    reply(read.id, '{"limitMiB":128}');
    reply(write.id, '{"limitMiB":0}');
    expect(JSON.parse(await usage).limitMiB).toBe(128);
    expect(JSON.parse(await change).limitMiB).toBe(0);
    const en = await getLocalizedStrings('en');
    expect(en.language).toBeTruthy();
    expect(await getLocalizedStrings('unavailable')).toEqual(en);
});

test('iOS preferences use the local database without browser storage', async () => {
    const call = vi
        .fn()
        .mockResolvedValueOnce([])
        .mockResolvedValueOnce(1)
        .mockResolvedValueOnce([['dark']])
        .mockResolvedValueOnce([['theme', 'dark']])
        .mockResolvedValueOnce(1);
    const storage = appStorage(call);
    expect(await storage.Get('theme')).toBe('');
    await storage.Set('theme', 'dark');
    expect(call.mock.calls[1][2]).toEqual({ '@key': 'pc:theme', '@value': 'dark' });
    expect(await storage.Get('theme')).toBe('dark');
    expect(JSON.parse(await storage.GetAll())).toEqual({ theme: 'dark' });
    await storage.Remove('theme');
    expect(call.mock.calls[4][2]).toEqual({ '@key': 'pc:theme' });
});

test('paired memo editors preserve the original value and skip the local SQLite copy', async () => {
    const local = vi.fn();
    database.setUserMemo = local;
    const call = vi.fn().mockResolvedValueOnce({ usr_demo: 'old', wrld_demo: 'visit' });
    await initMemos(call);
    expect(await database.getAllUserMemos()).toEqual([{ userId: 'usr_demo', memo: 'old' }]);
    expect((await database.getUserMemo('usr_demo')).memo).toBe('old');
    await database.setUserMemo({ userId: 'usr_demo', memo: 'next' });
    expect(call).toHaveBeenLastCalledWith('memo', 'usr_demo', 'old', 'next');
    await database.deleteUserMemo('usr_demo');
    expect(call).toHaveBeenLastCalledWith('memo', 'usr_demo', 'next', '');
    expect(local).not.toHaveBeenCalled();
});

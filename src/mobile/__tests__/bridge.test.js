import { expect, test, vi } from 'vitest';

vi.mock('@/app.js', () => ({}));
vi.mock('@/services/database', () => ({ database: {} }));
vi.mock('@/coordinators/memoCoordinator', () => ({ getAllUserMemos: vi.fn() }));

import { database } from '@/services/database';
import { initMemos } from '../memos';

test('desktop requests preserve optional SQL fields and match out-of-order replies', async () => {
    const send = vi.fn();
    window.HybridWebView = { SendRawMessage: send };
    await import('../boot');
    expect(send).toHaveBeenCalledWith('ready');
    await window.startVrcx('test');
    const invoke = window.interopApi.callDotNetMethod;
    const insert = invoke('SQLite', 'ExecuteNonQuery', ['INSERT', { '@image_url': undefined, '@seen': 0 }]);
    const select = invoke('SQLite', 'Execute', ['SELECT', null]);
    const [first, second] = send.mock.calls.slice(1).map(([text]) => JSON.parse(text));
    expect(first.args[1]).toEqual({ '@image_url': null, '@seen': 0 });
    const reply = (id, value) =>
        window.dispatchEvent(
            new CustomEvent('HybridWebViewMessageReceived', {
                detail: { message: JSON.stringify({ id, value }) }
            })
        );
    reply(second.id, [[42]]);
    reply(first.id, 1);
    expect(await select).toEqual([[42]]);
    expect(await insert).toBe(1);
    expect(await invoke('WebApi', 'GetCookies', [])).toBe('');
    expect(send).toHaveBeenCalledTimes(3);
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

import { afterEach, expect, test, vi } from 'vitest';
import { refreshMobileMemos } from '../mobileSync';
import { getUserMemo } from '../memoCoordinator';
import { refreshMergedData } from '../refreshMergedData';
import { serverRecordsFeed } from '../../services/feedRecorder';

vi.mock('../memoCoordinator', () => ({ getUserMemo: vi.fn() }));
vi.mock('../refreshMergedData', () => ({ refreshMergedData: vi.fn() }));

afterEach(() => {
    refreshMobileMemos(false);
    vi.useRealTimers();
    vi.unstubAllGlobals();
});

test('PC polls the authenticated hub for recording ownership and clears it on failure or disconnect', async () => {
    vi.useFakeTimers();
    const poll = vi.fn()
        .mockResolvedValueOnce('["@feed:usr_self","@history","usr_friend"]')
        .mockRejectedValueOnce(new Error('offline'))
        .mockResolvedValueOnce('["@feed:usr_self"]')
        .mockResolvedValueOnce('[]')
        .mockResolvedValueOnce('["@feed:usr_self"]');
    vi.stubGlobal('AppApi', { MobileSyncChanges: poll });
    refreshMobileMemos(true);
    await vi.advanceTimersByTimeAsync(0);
    expect(serverRecordsFeed('usr_self')).toBe(true);
    expect(refreshMergedData).toHaveBeenCalledOnce();
    expect(getUserMemo).toHaveBeenCalledExactlyOnceWith('usr_friend');
    for (const active of [false, true, false, true]) {
        await vi.advanceTimersByTimeAsync(5000);
        expect(serverRecordsFeed('usr_self')).toBe(active);
    }
    refreshMobileMemos(false);
    expect(serverRecordsFeed('usr_self')).toBe(false);
});

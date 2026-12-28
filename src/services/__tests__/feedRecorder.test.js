import { afterEach, expect, test, vi } from 'vitest';
import { serverRecordsFeed, setFeedRecorder } from '../feedRecorder';
import { feed } from '../database/feed';
import sqliteService from '../sqlite';

vi.mock('../database', () => ({ dbVars: { userId: 'usr_self', userPrefix: 'usrself' } }));
vi.mock('../sqlite', () => ({ default: { executeInsert: vi.fn().mockResolvedValue(42) } }));

afterEach(() => {
    setFeedRecorder();
    vi.useRealTimers();
    vi.clearAllMocks();
});

test('only the confirmed account delegates Feed recording and the role expires', () => {
    vi.useFakeTimers();
    setFeedRecorder('usr_self', Date.now() + 9999999);
    expect(serverRecordsFeed('usr_self')).toBe(true);
    expect(serverRecordsFeed('usr_other')).toBe(false);
    vi.advanceTimersByTime(150000);
    expect(serverRecordsFeed('usr_self')).toBe(false);
});

test('live previews skip local Feed inserts until Docker stops tracking', async () => {
    const sample = { userId: 'usr_friend', created_at: '2026-12-23T15:12:28.186Z' };
    const ids = new Set();
    setFeedRecorder('usr_self', Date.now() + 10000);
    for (const type of ['Online', 'Offline', 'GPS', 'Bio', 'Avatar', 'Status']) {
        const method = type === 'Online' || type === 'Offline' ? 'OnlineOffline' : type;
        const event = await feed[`add${method}ToDatabase`]({ ...sample, type });
        expect(event.type).toBe(type);
        ids.add(event.rowId);
    }
    expect(ids.size).toBe(6);
    expect(sqliteService.executeInsert).not.toHaveBeenCalled();
    setFeedRecorder();
    expect((await feed.addOnlineOfflineToDatabase({ ...sample, type: 'Online' })).rowId).toBe(42);
    expect(sqliteService.executeInsert).toHaveBeenCalledTimes(1);
});

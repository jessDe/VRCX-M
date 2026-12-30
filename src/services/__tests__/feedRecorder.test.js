import { afterEach, expect, test, vi } from 'vitest';
import { serverRecordsFeed, setFeedRecorder } from '../feedRecorder';
import { dockerAccount } from '../docker';
import { feed } from '../database/feed';
import sqliteService from '../sqlite';

vi.mock('../database', () => ({ dbVars: { userId: 'usr_self', userPrefix: 'usrself' } }));
vi.mock('../sqlite', () => ({ default: { execute: vi.fn(), executeInsert: vi.fn().mockResolvedValue(42) } }));

afterEach(() => {
    dockerAccount.value = '';
    delete window.vrcxMobile;
    setFeedRecorder();
    vi.useRealTimers();
    vi.clearAllMocks();
});

test('Docker sessions keep recording on the server even after a timeout, without a delayed Offline preview', async () => {
    window.vrcxMobile = { serverAccount: 'usr_self' };
    const sample = { userId: 'usr_friend', created_at: '2026-12-23T15:12:28.186Z' };
    setFeedRecorder();
    expect(serverRecordsFeed('usr_self')).toBe(true);
    expect(serverRecordsFeed('usr_other')).toBe(false);
    const offline = await feed.addOnlineOfflineToDatabase({ ...sample, type: 'Offline' }, Date.now());
    expect(offline).toBeUndefined();
    await feed.addOnlineOfflineToDatabase({ ...sample, type: 'Online' });
    expect(sqliteService.execute).not.toHaveBeenCalled();
    expect(sqliteService.executeInsert).not.toHaveBeenCalled();
});

test('a Docker connection suppresses delayed Offline previews and local inserts', async () => {
    dockerAccount.value = 'usr_self';
    const entry = { userId: 'usr_friend', type: 'Offline', created_at: new Date().toISOString() };
    expect(await feed.addOnlineOfflineToDatabase(entry, Date.now() - 170000)).toBeUndefined();
    expect(sqliteService.execute).not.toHaveBeenCalled();
    expect(sqliteService.executeInsert).not.toHaveBeenCalled();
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

test('a synced Offline during the delay suppresses the preview and fallback insert until another Online', async () => {
    const since = Date.parse('2026-12-23T15:12:28.186Z');
    const entry = { userId: 'usr_friend', type: 'Offline', created_at: new Date(since + 170000).toISOString() };
    const record = () => feed.addOnlineOfflineToDatabase(entry, since);
    sqliteService.execute.mockImplementationOnce((read) => read(['Offline']));
    setFeedRecorder('usr_self', Date.now() + 10000);
    expect(await record()).toBeUndefined();
    expect(sqliteService.execute).toHaveBeenCalledWith(expect.any(Function), expect.stringContaining('LIMIT 1'), {
        '@user_id': 'usr_friend',
        '@since': '2026-12-23T15:12:26.186Z'
    });
    setFeedRecorder();
    sqliteService.execute.mockImplementationOnce((read) => read(['Offline']));
    expect(await record()).toBeUndefined();
    expect(sqliteService.executeInsert).not.toHaveBeenCalled();
    sqliteService.execute.mockImplementationOnce((read) => read(['Online']));
    expect((await record()).rowId).toBe(42);
});

import { afterEach, expect, test, vi } from 'vitest';
import { dockerAccount, dockerConnected, dockerDownloads, dockerPaused, dockerSocket, restoreDocker } from '../docker';
import { serverRecordsFeed, setFeedRecorder } from '../feedRecorder';
import { instanceEpoch } from '../instanceTimers';

afterEach(() => {
    dockerAccount.value = '';
    dockerPaused.value = false;
    vi.useRealTimers();
    vi.unstubAllGlobals();
});

test('Docker stays connected during a pipeline outage and resets on disconnect, pause and close', async () => {
    vi.useFakeTimers();
    dockerAccount.value = 'usr_docker';
    const read = vi
        .fn()
        .mockResolvedValueOnce('{"serverConnected":true,"connected":false,"messages":[]}')
        .mockRejectedValueOnce(new Error('offline'))
        .mockResolvedValue('{"serverConnected":true,"connected":true,"messages":[]}');
    vi.stubGlobal('AppApi', { ReadDockerPipeline: read });
    const socket = dockerSocket();
    socket.onopen = vi.fn();
    expect(dockerConnected.value).toBe(false);
    await vi.advanceTimersByTimeAsync(0);
    expect(dockerConnected.value).toBe(true);
    expect(socket.onopen).not.toHaveBeenCalled();
    await vi.advanceTimersByTimeAsync(500);
    expect(dockerConnected.value).toBe(false);
    await vi.advanceTimersByTimeAsync(500);
    expect(dockerConnected.value).toBe(true);
    expect(socket.onopen).toHaveBeenCalledOnce();
    dockerPaused.value = true;
    await vi.advanceTimersByTimeAsync(500);
    expect(dockerConnected.value).toBe(false);
    dockerPaused.value = false;
    await vi.advanceTimersByTimeAsync(500);
    expect(dockerConnected.value).toBe(true);
    socket.close();
    expect(dockerConnected.value).toBe(false);
});

test('download samples replace earlier polls and never carry across accounts', async () => {
    vi.useFakeTimers();
    dockerAccount.value = 'usr_first';
    const downloadHistory = new Array(60).fill(100);
    const read = vi
        .fn()
        .mockResolvedValue(JSON.stringify({ serverConnected: true, connected: true, messages: [], downloadHistory }));
    vi.stubGlobal('AppApi', { ReadDockerPipeline: read });
    const socket = dockerSocket();
    await vi.advanceTimersByTimeAsync(500);
    expect(dockerDownloads.value).toEqual(downloadHistory);
    dockerAccount.value = 'usr_next';
    await vi.advanceTimersByTimeAsync(500);
    expect(dockerDownloads.value).toEqual([]);
    socket.close();
});

test('a Docker timer snapshot keeps its native receipt time and survives idle polls and outages', async () => {
    vi.useFakeTimers();
    dockerAccount.value = 'usr_docker';
    const user = { id: 'usr_friend', location: 'wrld_test:1', $location_at: 120000 };
    const timers = {
        Account: 'usr_docker',
        Now: 100000,
        People: [{ UserId: 'usr_friend', Location: 'wrld_test:1', Since: 10000 }]
    };
    const frame = { connected: true, messages: ['friend-location'], timers, receivedAt: 123000 };
    const read = vi
        .fn()
        .mockResolvedValueOnce(JSON.stringify(frame))
        .mockRejectedValueOnce(new Error('offline'))
        .mockResolvedValue('{"connected":true,"messages":[]}');
    vi.stubGlobal('AppApi', { ReadDockerPipeline: read });
    const socket = dockerSocket();
    socket.onmessage = vi.fn();
    await vi.advanceTimersByTimeAsync(1000);
    expect(instanceEpoch(user)).toBe(33000);
    expect(socket.onmessage).toHaveBeenCalledWith({ data: 'friend-location' });

    dockerPaused.value = true;
    expect(instanceEpoch(user)).toBe(user.$location_at);
    read.mockResolvedValue(JSON.stringify(frame));
    await vi.advanceTimersByTimeAsync(500);
    expect(instanceEpoch(user)).toBe(user.$location_at);
    dockerPaused.value = false;
    await vi.advanceTimersByTimeAsync(500);
    expect(instanceEpoch(user)).toBe(33000);
    dockerAccount.value = 'usr_other';
    expect(instanceEpoch(user)).toBe(user.$location_at);
    await vi.advanceTimersByTimeAsync(500);
    expect(instanceEpoch(user)).toBe(user.$location_at);
    socket.close();
});

test('the restored account never falls back to local recording on lease or connection loss', async () => {
    vi.useFakeTimers();
    const restore = vi.fn().mockResolvedValue('usr_docker');
    vi.stubGlobal('AppApi', { RestoreDocker: restore });
    await restoreDocker('usr_previous');
    expect(restore).toHaveBeenCalledWith('usr_previous', false);
    setFeedRecorder();
    vi.advanceTimersByTime(600000);
    expect(serverRecordsFeed('usr_docker')).toBe(true);
    expect(serverRecordsFeed('usr_other')).toBe(false);
    dockerAccount.value = '';
    expect(serverRecordsFeed('usr_docker')).toBe(false);
});

test('sign-out leaves Docker selected but paused until an explicit reconnect', async () => {
    const restore = vi.fn(async (_account, reconnect) => (reconnect ? 'usr_docker' : 'paused:usr_docker'));
    vi.stubGlobal('AppApi', { RestoreDocker: restore });
    await restoreDocker('');
    expect(dockerAccount.value).toBe('usr_docker');
    expect(dockerPaused.value).toBe(true);
    await restoreDocker('usr_docker', true);
    expect(dockerPaused.value).toBe(false);
    expect(dockerAccount.value).toBe('usr_docker');
});

test('relayed events resume on the same connection source and stop on sign-out', async () => {
    vi.useFakeTimers();
    const read = vi
        .fn()
        .mockResolvedValueOnce('{"connected":true,"messages":["user-update"]}')
        .mockRejectedValueOnce(new Error('offline'))
        .mockResolvedValue('{"connected":true,"messages":["friend-add"]}');
    vi.stubGlobal('AppApi', { ReadDockerPipeline: read });
    const direct = vi.fn();
    vi.stubGlobal('WebSocket', direct);
    const socket = dockerSocket();
    socket.onopen = vi.fn();
    socket.onoffline = vi.fn();
    socket.onmessage = vi.fn();
    await vi.advanceTimersByTimeAsync(1000);
    expect(socket.onopen).toHaveBeenCalledTimes(2);
    expect(socket.onoffline).toHaveBeenCalledOnce();
    expect(socket.onmessage.mock.calls.map(([event]) => event.data)).toEqual(['user-update', 'friend-add']);
    socket.close();
    await vi.advanceTimersByTimeAsync(10000);
    expect(read).toHaveBeenCalledTimes(3);
    expect(direct).not.toHaveBeenCalled();
});

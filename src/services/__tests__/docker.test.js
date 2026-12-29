import { afterEach, expect, test, vi } from 'vitest';
import { dockerAccount, dockerPaused, dockerSocket, restoreDocker } from '../docker';
import { serverRecordsFeed, setFeedRecorder } from '../feedRecorder';

afterEach(() => {
    dockerAccount.value = '';
    dockerPaused.value = false;
    vi.useRealTimers();
    vi.unstubAllGlobals();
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

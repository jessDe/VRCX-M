import { ref, watch } from 'vue';

import { clearInstanceTimers, setInstanceTimers } from './instanceTimers';

// The protected pairing stays in the native client. A selected server remains
// authoritative even while it cannot be reached.
export const dockerAccount = ref('');
export const dockerConnected = ref(false);
export const dockerPaused = ref(false);
export const dockerLoginError = ref('');

watch(
    [dockerAccount, dockerPaused],
    () => {
        dockerConnected.value = false;
        clearInstanceTimers();
    },
    { flush: 'sync' }
);

export async function restoreDocker(lastAccount = '', reconnect = false) {
    const saved = await AppApi.RestoreDocker(lastAccount || '', reconnect);
    dockerPaused.value = saved.startsWith('paused:');
    dockerAccount.value = dockerPaused.value ? saved.slice(7) : saved;
}

// The native listener reconnects to the pinned server. Only sanitized pipeline
// messages reach this renderer. There is no client-side VRChat socket or token.
export function dockerSocket() {
    const account = dockerAccount.value;
    let active = true;
    let connected = false;
    let timer;
    const socket = {
        onopen: null,
        onoffline: null,
        onclose: null,
        onmessage: null,
        onerror: null,
        close() {
            active = false;
            dockerConnected.value = false;
            clearTimeout(timer);
        }
    };
    async function read() {
        let frame;
        try {
            frame = JSON.parse(await AppApi.ReadDockerPipeline());
        } catch {
            frame = { connected: false, messages: [] };
        }
        if (!active) return;
        // A Docker heartbeat with an offline VRChat pipeline is still a live connection.
        dockerConnected.value =
            account === dockerAccount.value && !dockerPaused.value && frame.serverConnected === true;
        if (frame.timers && !dockerPaused.value && frame.timers.Account === dockerAccount.value) {
            setInstanceTimers(frame.timers, dockerAccount.value, frame.receivedAt);
        }
        if (connected !== frame.connected) {
            connected = frame.connected;
            if (connected) socket.onopen?.();
            else socket.onoffline?.();
        }
        for (const data of frame.messages) {
            if (!active) return;
            socket.onmessage?.({ data });
        }
        if (active) timer = setTimeout(read, frame.messages.length >= 64 ? 0 : 500);
    }
    timer = setTimeout(read, 0);
    return socket;
}

<template>
    <section class="phone-log-tools shrink-0 border-b p-2 text-xs">
        <div class="flex items-center gap-2">
            <Button class="flex-1" variant="outline" :disabled="busy" @click="choose('importLog')">
                <i class="ri-file-upload-line" /> Import log
            </Button>
            <Button
                class="flex-1"
                :variant="watching ? 'secondary' : 'outline'"
                :disabled="busy"
                @click="choose(watching ? 'stopLogs' : 'watchLogs')">
                <i :class="watching ? 'ri-stop-circle-line' : 'ri-folder-open-line'" />
                {{ watching ? 'Stop watching' : 'Watch folder' }}
            </Button>
            <Button variant="ghost" aria-label="Log setup" :aria-expanded="help" @click="help = !help">
                <i class="ri-information-line text-lg" />
            </Button>
        </div>
        <p v-if="help" class="mt-2 leading-relaxed">
            Enable full logs in VRChat’s Debug settings. On iOS, find VRChat in Files. On Android, save a log from Debug
            → Share Log File. Select a .txt or .log file, or watch its folder. VRCX checks every 30 seconds in the
            foreground and on return during this session. History merges with your paired PC when sync is enabled.
        </p>
        <p v-if="message || busy" class="mt-1 text-muted-foreground" role="status">
            {{ busy ? 'Choosing or reading logs…' : message }}
        </p>
    </section>
</template>

<script setup>
    import { ref } from 'vue';
    import { useEventListener } from '@vueuse/core';
    import { useRoute } from 'vue-router';
    import { Button } from '@/components/ui/button';
    import { useGameLogStore } from '@/stores/gameLog';

    const route = useRoute();
    const gameLog = useGameLogStore();
    const watching = ref(false);
    const busy = ref(false);
    const help = ref(false);
    const message = ref('');

    async function choose(method) {
        busy.value = true;
        try {
            await window.vrcxMobile.call(method);
        } catch (error) {
            message.value = error.message;
        } finally {
            busy.value = false;
        }
    }

    useEventListener(window, 'vrcx:logs', async ({ detail }) => {
        watching.value = detail.watching;
        message.value = detail.message;
        if (!detail.changed || route.name !== 'game-log') return;
        try {
            if (gameLog.sessionsViewMode === 'sessions') await gameLog.loadSessionsSegments();
            else await gameLog.gameLogTableLookup();
        } catch {
            message.value = 'History saved. Reopen Game Log to refresh.';
        }
    });
</script>

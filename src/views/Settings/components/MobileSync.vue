<template>
    <SettingsGroup title="Mobile sync">
        <template #description>
            On trusted Wi-Fi, share this account’s friends, notes and activity, plus this database’s local favorites,
            visits and memos. A paired phone can edit local memos. Signing out or quitting ends sharing.
        </template>
        <div class="flex flex-col gap-3 py-2">
            <div class="flex flex-wrap items-center gap-3">
                <select
                    v-model="address"
                    class="rounded-md border bg-background p-2"
                    :disabled="busy || !!code"
                    aria-label="Private network address">
                    <option v-for="ip in addresses" :key="ip" :value="ip">{{ ip }}</option>
                </select>
                <Button v-if="!code" size="sm" :disabled="busy || !address" @click="toggle(true)">Start sync</Button>
                <template v-else>
                    <span class="text-sm">{{ status }}</span>
                    <Button size="sm" variant="outline" @click="show = !show">
                        {{ show ? 'Hide code' : 'Show pairing code' }}
                    </Button>
                    <Button size="sm" variant="destructive" :disabled="busy" @click="toggle(false)">Stop sync</Button>
                </template>
            </div>
            <p v-if="error" role="alert" class="text-sm text-destructive">{{ error }}</p>
            <p v-else-if="!addresses.length && !busy" class="text-sm">Connect to a private IPv4 network to start.</p>
            <div v-if="show && code" class="flex flex-wrap items-center gap-4">
                <img :src="qr" width="216" height="216" alt="Private VRCX pairing code" />
                <div class="flex min-w-48 flex-1 flex-col gap-2 text-sm">
                    <p>
                        Scan with your phone’s camera or text scanner. Copy the full text into VRCX Mobile. Keep this
                        code private. Anyone with it on this network can sync until you stop.
                    </p>
                    <input
                        readonly
                        class="rounded-md border bg-background p-2 font-mono select-text"
                        aria-label="Pairing code"
                        :value="code"
                        @focus="$event.target.select()" />
                </div>
            </div>
        </div>
    </SettingsGroup>
</template>

<script setup>
    import { onMounted, onUnmounted, ref } from 'vue';
    import QRCode from 'qrcode';
    import { Button } from '@/components/ui/button';
    import { useUserStore } from '@/stores';
    import { refreshMobileMemos } from '@/coordinators/mobileSync';
    import SettingsGroup from './SettingsGroup.vue';

    const user = useUserStore();
    const addresses = ref([]);
    const address = ref('');
    const code = ref('');
    const qr = ref('');
    const error = ref('');
    const status = ref('');
    const busy = ref(false);
    const show = ref(false);
    let timer;

    async function refresh() {
        const info = JSON.parse(await AppApi.MobileSyncInfo());
        addresses.value = info.addresses;
        address.value =
            info.code?.split('|')[1] || (info.addresses.includes(address.value) ? address.value : info.addresses[0]);
        status.value = info.status;
        code.value = info.code || '';
        refreshMobileMemos(!!code.value);
        if (!code.value) qr.value = '';
        else if (!qr.value) qr.value = await QRCode.toDataURL(code.value, { width: 432 });
    }

    async function toggle(enable) {
        busy.value = true;
        error.value = '';
        try {
            if (enable) await AppApi.StartMobileSync(address.value, user.currentUser.id);
            else await AppApi.StopMobileSync();
            show.value = enable;
        } catch {
            error.value = 'Could not change sync. Check the selected network and TCP port 47853.';
        } finally {
            busy.value = false;
            await refresh();
        }
    }

    onMounted(() => {
        refresh();
        timer = setInterval(() => {
            if (!busy.value) refresh();
        }, 5000);
    });
    onUnmounted(() => clearInterval(timer));
</script>

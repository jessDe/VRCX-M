<template>
    <SettingsGroup title="Mobile sync">
        <template #description>
            Merge history, notifications, favorites, tags and memos over trusted Wi-Fi. Local favorites, game logs
            (including private instances) and memos may include other accounts in this database.
            Signing out or quitting ends sharing.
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
            <div v-if="login && code" class="rounded-md border p-4" role="status">
                <strong>Sign your phone in as {{ user.currentUser.displayName }}?</strong>
                <p class="my-2 font-mono text-2xl tracking-widest">{{ login }}</p>
                <p class="mb-3 text-sm">Only approve if you just scanned this PC and the same code is on your phone.
                    This gives the phone access to your VRChat account.</p>
                <div class="flex gap-2">
                    <Button size="sm" variant="outline" :disabled="busy" @click="resolveLogin(false)">Dismiss</Button>
                    <Button size="sm" :disabled="busy" @click="resolveLogin(true)">Approve matching code</Button>
                </div>
            </div>
            <div v-if="show && code" class="flex flex-wrap items-center gap-4">
                <img :src="qr" width="280" height="280" alt="Private VRCX pairing code" />
                <div class="flex min-w-48 flex-1 flex-col gap-2 text-sm">
                    <p>
                        In VRCX Mobile choose Scan PC QR code. Stay on this screen to approve sign-in.
                        Keep this QR private. Anyone with it on this network can read and add records until you stop.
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
    import { request } from '@/services/request';
    import { Button } from '@/components/ui/button';
    import { useUserStore } from '@/stores';
    import { refreshMobileMemos } from '@/coordinators/mobileSync';
    import SettingsGroup from './SettingsGroup.vue';

    const user = useUserStore();
    const addresses = ref([]);
    const address = ref('');
    const code = ref('');
    const login = ref('');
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
        const changed = code.value !== (info.code || '');
        code.value = info.code || '';
        login.value = info.login || '';
        refreshMobileMemos(!!code.value);
        if (!code.value) qr.value = '';
        else if (changed || !qr.value) qr.value = await QRCode.toDataURL(code.value, { width: 560 });
    }

    async function resolveLogin(approve) {
        const userCode = login.value;
        const account = user.currentUser.id;
        busy.value = true;
        error.value = '';
        try {
            if (!(await AppApi.TakeMobileLogin(account, userCode)) || user.currentUser.id !== account) {
                error.value = 'Request expired. Scan the code again.';
                return;
            }
            if (approve) {
                await request('auth/device/approve', { method: 'POST', params: { userCode } });
                show.value = false;
            }
        } catch {
            error.value = 'VRChat could not approve this device. Cancel on the phone and scan again.';
        } finally {
            login.value = '';
            busy.value = false;
            await refresh();
        }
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
        }, 2000);
    });
    onUnmounted(() => clearInterval(timer));
</script>

<template>
    <div class="phone flex min-w-0 flex-1 flex-col bg-sidebar text-sidebar-foreground">
        <header class="flex shrink-0 items-center gap-2 border-b px-2 py-1">
            <Button variant="ghost" class="min-w-0 px-2" @click="showUserDialog(user.currentUser.id)">
                <span class="size-2 rounded-full" :class="wsState.connected ? 'bg-green-500' : 'bg-muted-foreground'" />
                <span class="truncate">{{ user.currentUser.displayName }}</span>
            </Button>
            <Button
                v-if="panel === 'route' && route.name === 'dashboard'"
                variant="ghost"
                class="min-w-0 flex-1"
                @click="dashboards.setEditingDashboardId(route.params.id)">
                <span class="truncate">{{ dashboards.getDashboard(route.params.id)?.name }}</span>
                <i class="ri-pencil-line" />
            </Button>
            <strong v-else class="flex-1 truncate text-center text-sm">{{ label(current) }}</strong>
            <Button variant="ghost" class="px-2" @click="call('library')">
                <i class="ri-computer-line text-lg" /> PC{{ sync }}
            </Button>
        </header>
        <GameLogControls v-show="panel === 'route' && route.name === 'game-log'" />
        <div class="min-h-0 flex-1 overflow-hidden">
            <Sidebar v-show="panel === 'friends'" />
            <main v-show="panel === 'route'" class="h-full" :data-view="route.name">
                <RouterView v-slot="{ Component }">
                    <KeepAlive :max="5" exclude="ChartsInstance, ChartsMutual">
                        <component :is="Component" />
                    </KeepAlive>
                </RouterView>
            </main>
            <section v-if="panel === 'more'" class="grid max-h-full grid-cols-2 gap-2 overflow-auto p-3 sm:grid-cols-3">
                <Button variant="outline" class="h-12 justify-start" @click="launch.showLaunchDialog('')">
                    <i class="ri-play-line text-xl" /> Launch VRChat
                </Button>
                <Button
                    v-for="item in more"
                    :key="item.key"
                    variant="outline"
                    class="h-auto min-h-12 justify-start whitespace-normal text-left"
                    @click="select(item)">
                    <i :class="item.icon" class="text-xl" /> {{ label(item) }}
                </Button>
                <Button
                    v-for="dashboard in dashboards.dashboards"
                    :key="dashboard.id"
                    variant="outline"
                    class="h-12 justify-start"
                    @click="openDashboard(dashboard.id)">
                    <i :class="dashboard.icon" class="text-xl" /><span class="truncate">{{ dashboard.name }}</span>
                </Button>
                <Button variant="outline" class="h-12" :disabled="!dashboards.loaded" @click="createDashboard">
                    {{ t('dashboard.new_dashboard') }}
                </Button>
                <Button variant="outline" class="h-12" @click="call('native')">Native mode</Button>
                <Button variant="outline" class="h-12" @click="call('open', 'https://status.vrchat.com/')"
                    >VRChat status</Button
                >
                <Button variant="outline" class="h-12" @click="call('logout')">Sign out</Button>
            </section>
        </div>
        <nav class="grid shrink-0 grid-cols-5 border-t p-1">
            <Button
                v-for="item in tabs"
                :key="item.key"
                :variant="activeTab === item.key ? 'secondary' : 'ghost'"
                class="h-14 min-w-0 flex-col gap-0 px-1 text-xs"
                @click="select(item)">
                <i :class="item.icon" class="text-xl" />
                <span class="max-w-full truncate">{{ label(item) }}</span>
            </Button>
        </nav>
    </div>
</template>

<script setup>
    import { computed, onMounted, ref, watch } from 'vue';
    import { useEventListener } from '@vueuse/core';
    import { useI18n } from 'vue-i18n';
    import { useRouter, useRoute } from 'vue-router';
    import { navDefinitions } from '@/shared/constants/ui';
    import { Button } from '@/components/ui/button';
    import { useUserStore } from '@/stores/user';
    import { useLaunchStore } from '@/stores/launch';
    import { useDashboardStore } from '@/stores/dashboard';
    import { refreshMergedData } from '@/coordinators/refreshMergedData';
    import { setFeedRecorder } from '@/services/feedRecorder';
    import { showUserDialog } from '@/coordinators/userCoordinator';
    import { wsState } from '@/services/websocket';
    import Sidebar from '@/views/Sidebar/Sidebar.vue';
    import GameLogControls from './GameLogControls.vue';
    import './mobile.css';

    const { call } = window.vrcxMobile;
    const user = useUserStore();
    const launch = useLaunchStore();
    const dashboards = useDashboardStore();
    dashboards.ensureLoaded();
    const router = useRouter();
    const route = useRoute();
    const { t } = useI18n();
    const panel = ref('friends');
    const sync = ref('');
    const tabs = [
        { key: 'friends', icon: 'ri-group-line', title: 'Friends' },
        ...['feed', 'search', 'notification'].map((key) => navDefinitions.find((item) => item.key === key)),
        { key: 'more', icon: 'ri-menu-line', title: 'More' }
    ];
    const more = [
        ...navDefinitions.filter(
            ({ routeName }) =>
                routeName &&
                !['player-list', 'tools', 'screenshot-metadata', 'gallery'].includes(routeName) &&
                !tabs.some((item) => item.key === routeName)
        ),
        { key: 'settings', routeName: 'settings', icon: 'ri-settings-line', labelKey: 'nav_tooltip.settings' }
    ];
    const label = (item) => (item?.labelKey ? t(item.labelKey) : (item?.title ?? 'VRCX'));
    const current = computed(() =>
        [...tabs, ...more].find(
            (item) => (item.routeName ?? item.key) === (panel.value === 'route' ? route.name : panel.value)
        )
    );
    const activeTab = computed(() => (tabs.includes(current.value) ? current.value.key : 'more'));
    function openDashboard(id) {
        panel.value = 'route';
        return router.push({ name: 'dashboard', params: { id } });
    }
    async function createDashboard() {
        const dashboard = await dashboards.createDashboard(t('dashboard.default_name'));
        await openDashboard(dashboard.id);
        dashboards.setEditingDashboardId(dashboard.id);
    }
    function select(item) {
        panel.value = item.routeName ? 'route' : item.key;
        if (item.routeName) router.push({ name: item.routeName });
    }
    watch(
        () => route.name,
        () => {
            panel.value = 'route';
        }
    );
    useEventListener(window, 'vrcx:sync', ({ detail }) => {
        sync.value = detail;
    });
    useEventListener(window, 'vrcx:merged', refreshMergedData);
    useEventListener(window, 'vrcx:feedOwner', ({ detail }) => setFeedRecorder(detail?.account, detail?.until));
    useEventListener(window, 'vrcx:back', () => {
        if (document.querySelector('[role=dialog], [role=menu], [role=alertdialog]')) {
            document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
        } else if (panel.value !== 'friends') panel.value = 'friends';
        else call('minimize');
    });
    onMounted(() => call('mounted'));
</script>

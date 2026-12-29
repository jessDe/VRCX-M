<template>
    <div class="phone flex min-h-0 min-w-0 flex-1 flex-col bg-sidebar text-sidebar-foreground">
        <header class="phone-header">
            <button v-if="nested" type="button" class="phone-back" aria-label="Back to More" @click="panel = 'more'">
                <i class="ri-arrow-left-line" aria-hidden="true" />
            </button>
            <button
                v-else
                type="button"
                class="phone-account"
                :aria-label="user.currentUser.displayName"
                @click="showUserDialog(user.currentUser.id)">
                <Avatar class="size-9">
                    <AvatarImage :src="userImage(user.currentUser, true)" class="object-cover" />
                    <AvatarFallback>{{ initial }}</AvatarFallback>
                </Avatar>
                <span class="phone-presence" :class="wsState.connected ? 'bg-green-500' : 'bg-muted-foreground'" />
            </button>
            <button
                v-if="panel === 'route' && route.name === 'dashboard'"
                type="button"
                class="flex min-w-0 items-center gap-2"
                @click="dashboards.setEditingDashboardId(route.params.id)">
                <strong class="truncate">{{ dashboards.getDashboard(route.params.id)?.name }}</strong>
                <i class="ri-pencil-line text-muted-foreground" />
            </button>
            <strong v-else role="heading" aria-level="1">{{ label(current) }}</strong>
            <div class="flex items-center gap-1">
                <button
                    v-if="inGameLog"
                    type="button"
                    class="phone-files"
                    aria-label="Import or watch game logs"
                    aria-controls="phone-log-tools"
                    :aria-expanded="logToolsOpen"
                    @click="logToolsOpen = !logToolsOpen">
                    <i :class="watchingLogs ? 'ri-folder-open-fill' : 'ri-folder-open-line'" aria-hidden="true" />
                </button>
                <button
                    type="button"
                    class="phone-library"
                    :data-status="sync?.trim()"
                    :aria-label="sync?.trim() === '!' ? 'PC library, sync failed' : 'PC library and sync'"
                    @click="call('library')">
                    <i class="ri-computer-line" aria-hidden="true" /> PC{{ sync }}
                </button>
            </div>
        </header>
        <GameLogControls v-show="inGameLog && logToolsOpen" id="phone-log-tools" />
        <div class="min-h-0 flex-1 overflow-hidden">
            <Sidebar v-show="panel === 'friends'" />
            <main v-show="panel === 'route'" class="h-full" :data-view="route.name">
                <RouterView v-slot="{ Component }">
                    <KeepAlive :max="5" exclude="ChartsInstance, ChartsMutual">
                        <component :is="Component" />
                    </KeepAlive>
                </RouterView>
            </main>
            <section v-show="panel === 'more'" class="phone-more" aria-label="More">
                <div class="phone-shortcuts">
                    <button type="button" @click="launch.showLaunchDialog('')">
                        <i class="ri-play-fill" aria-hidden="true" /> Launch VRChat
                    </button>
                    <button type="button" @click="select(settings)">
                        <i :class="settings.icon" aria-hidden="true" /> {{ label(settings) }}
                    </button>
                </div>
                <div>
                    <h2>{{ t('nav_tooltip.favorites') }}</h2>
                    <div class="phone-favorites">
                        <button
                            v-for="item in favorites"
                            :key="item.key"
                            type="button"
                            :aria-label="label(item)"
                            @click="select(item)">
                            <i :class="item.icon" aria-hidden="true" />
                            {{ t('side_panel.search_' + item.key.slice('favorite-'.length)) }}
                        </button>
                    </div>
                </div>
                <div v-for="group in sections" :key="group.title">
                    <h2>{{ t(group.title) }}</h2>
                    <div class="phone-menu">
                        <button v-for="item in group.items" :key="item.key" type="button" @click="select(item)">
                            <i :class="item.icon" aria-hidden="true" />
                            <span>{{ label(item) }}</span>
                            <i class="ri-arrow-right-s-line" aria-hidden="true" />
                        </button>
                    </div>
                </div>
                <div>
                    <h2>{{ t('dashboard.default_name') }}</h2>
                    <div class="phone-menu">
                        <button
                            v-for="dashboard in dashboards.dashboards"
                            :key="dashboard.id"
                            type="button"
                            @click="openDashboard(dashboard.id)">
                            <i :class="dashboard.icon" aria-hidden="true" /><span>{{ dashboard.name }}</span>
                            <i class="ri-arrow-right-s-line" aria-hidden="true" />
                        </button>
                        <button type="button" :disabled="!dashboards.loaded" @click="createDashboard">
                            <i class="ri-add-line" aria-hidden="true" />{{ t('dashboard.new_dashboard') }}
                        </button>
                    </div>
                </div>
                <div>
                    <h2>VRCX</h2>
                    <div class="phone-menu">
                        <button type="button" @click="call('native')">
                            <i class="ri-smartphone-line" aria-hidden="true" /> Native mode
                        </button>
                        <button type="button" @click="call('open', 'https://status.vrchat.com/')">
                            <i class="ri-pulse-line" aria-hidden="true" />{{ t('status.title') }}
                            <i class="ri-external-link-line" aria-hidden="true" />
                        </button>
                        <button type="button" @click="call('logout')">
                            <i class="ri-logout-box-r-line" aria-hidden="true" /> Sign out
                        </button>
                    </div>
                </div>
            </section>
        </div>
        <nav class="phone-tabs" aria-label="Main">
            <button
                v-for="item in tabs"
                :key="item.key"
                type="button"
                :aria-current="activeTab === item.key ? 'page' : undefined"
                :aria-label="label(item)"
                @click="select(item)">
                <i
                    :class="activeTab === item.key ? item.icon.replace(/-line$/, '-fill') : item.icon"
                    aria-hidden="true" />
                <span class="max-w-full truncate">{{ label(item) }}</span>
            </button>
        </nav>
    </div>
</template>

<script setup>
    import { computed, onMounted, onUnmounted, ref, watch } from 'vue';
    import { useEventListener } from '@vueuse/core';
    import { useI18n } from 'vue-i18n';
    import { useRouter, useRoute } from 'vue-router';
    import { navDefinitions } from '@/shared/constants/ui';
    import { Avatar, AvatarFallback, AvatarImage } from '@/components/ui/avatar';
    import { useUserDisplay } from '@/composables/useUserDisplay';
    import { useUserStore } from '@/stores/user';
    import { useLaunchStore } from '@/stores/launch';
    import { useDashboardStore } from '@/stores/dashboard';
    import { refreshMergedData } from '@/coordinators/refreshMergedData';
    import { setFeedRecorder } from '@/services/feedRecorder';
    import { clearInstanceTimers, setInstanceTimers } from '@/services/instanceTimers';
    import { showUserDialog } from '@/coordinators/userCoordinator';
    import { wsState } from '@/services/websocket';
    import Sidebar from '@/views/Sidebar/Sidebar.vue';
    import GameLogControls from './GameLogControls.vue';
    import './mobile.css';
    import './portraitLogs.css';
    import './portraitPeople.css';
    import './portraitSearch.css';
    import './portraitDetails.css';

    const { call } = window.vrcxMobile;
    const user = useUserStore();
    const { userImage } = useUserDisplay();
    const initial = computed(() => Array.from(user.currentUser.displayName || 'V')[0].toUpperCase());
    const launch = useLaunchStore();
    const dashboards = useDashboardStore();
    dashboards.ensureLoaded();
    const router = useRouter();
    const route = useRoute();
    const { t } = useI18n();
    const panel = ref('friends');
    const sync = ref('');
    const inGameLog = computed(() => panel.value === 'route' && route.name === 'game-log');
    const logToolsOpen = ref(false);
    const watchingLogs = ref(false);
    watch(inGameLog, () => {
        logToolsOpen.value = false;
    });
    useEventListener(window, 'vrcx:logs', ({ detail }) => {
        watchingLogs.value = detail.watching;
    });
    const tabs = [
        { key: 'friends', icon: 'ri-group-line', labelKey: 'side_panel.friends' },
        ...['feed', 'search', 'notification'].map((key) => navDefinitions.find((item) => item.key === key)),
        { key: 'more', icon: 'ri-apps-2-line', title: 'More' }
    ];
    const settings = {
        key: 'settings',
        routeName: 'settings',
        icon: 'ri-settings-line',
        labelKey: 'nav_tooltip.settings'
    };
    const more = navDefinitions.filter(
        ({ routeName }) =>
            routeName &&
            !['player-list', 'tools', 'screenshot-metadata', 'gallery'].includes(routeName) &&
            !tabs.some((item) => item.key === routeName)
    );
    const favorites = more.filter((item) => item.key.startsWith('favorite-'));
    const charts = more.filter((item) => item.key.startsWith('charts-'));
    const social = more.filter((item) => item.key.startsWith('friend') || item.key === 'moderation');
    const sections = [
        { title: 'nav_tooltip.social', items: social },
        {
            title: 'dialog.user.activity.header',
            items: more.filter((item) => ![...favorites, ...social, ...charts].includes(item))
        },
        { title: 'nav_tooltip.charts', items: charts }
    ];
    const label = (item) => (item?.labelKey ? t(item.labelKey) : (item?.title ?? 'VRCX'));
    const current = computed(() =>
        [...tabs, ...more, settings].find(
            (item) => (item.routeName ?? item.key) === (panel.value === 'route' ? route.name : panel.value)
        )
    );
    const activeTab = computed(() => (tabs.includes(current.value) ? current.value.key : 'more'));
    const nested = computed(() => panel.value === 'route' && activeTab.value === 'more');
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
    useEventListener(window, 'vrcx:instanceTimes', ({ detail }) =>
        setInstanceTimers(detail?.snapshot, window.vrcxMobile?.serverAccount, detail?.receivedAt)
    );
    onUnmounted(clearInstanceTimers);
    useEventListener(window, 'vrcx:back', () => {
        if (document.querySelector('[role=dialog], [role=menu], [role=alertdialog]')) {
            document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
        } else if (logToolsOpen.value) logToolsOpen.value = false;
        else if (nested.value) panel.value = 'more';
        else if (panel.value !== 'friends') panel.value = 'friends';
        else call('minimize');
    });
    onMounted(() => call('mounted'));
</script>

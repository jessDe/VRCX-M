import { afterEach, beforeEach, expect, test, vi } from 'vitest';
import { enableAutoUnmount, mount } from '@vue/test-utils';
import { nextTick, reactive } from 'vue';
import { i18n } from '@/plugins/i18n';
import MobileLayout from '../MobileLayout.vue';

const mocks = vi.hoisted(() => ({ call: vi.fn(), profile: vi.fn(), route: null }));
vi.mock('vue-router', () => ({
    useRoute: () => mocks.route,
    useRouter: () => ({ push: (target) => Object.assign(mocks.route, target) })
}));
vi.mock('@/stores/user', () => ({ useUserStore: () => ({ currentUser: { displayName: 'Sam', id: 'usr_demo' } }) }));
vi.mock('@/stores/launch', () => ({ useLaunchStore: () => ({}) }));
vi.mock('@/stores/dashboard', () => ({
    useDashboardStore: () => ({ dashboards: [], loaded: true, ensureLoaded: vi.fn() })
}));
vi.mock('@/composables/useUserDisplay', () => ({ useUserDisplay: () => ({ userImage: () => '' }) }));
vi.mock('@/coordinators/userCoordinator', () => ({ showUserDialog: mocks.profile }));
vi.mock('@/coordinators/refreshMergedData', () => ({ refreshMergedData: vi.fn() }));
vi.mock('@/services/feedRecorder', () => ({ setFeedRecorder: vi.fn() }));
vi.mock('@/services/websocket', () => ({ wsState: { connected: true } }));
vi.mock('@/views/Sidebar/Sidebar.vue', () => ({ default: { template: '<aside />' } }));
vi.mock('../GameLogControls.vue', () => ({ default: { template: '<section />' } }));

enableAutoUnmount(afterEach);
beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('vrcxMobile', { call: mocks.call });
    mocks.route = reactive({ name: 'feed', params: {} });
});
afterEach(() => vi.unstubAllGlobals());

function renderLayout() {
    return mount(MobileLayout, { attachTo: document.body, global: { plugins: [i18n], stubs: { RouterView: true } } });
}

async function back() {
    window.dispatchEvent(new CustomEvent('vrcx:back'));
    await nextTick();
}

test('back closes log tools, returns to More, then Friends before minimizing', async () => {
    const app = renderLayout();
    const tabs = app.findAll('.phone-tabs button');
    expect(tabs).toHaveLength(5);
    await tabs[4].trigger('click');
    await app
        .findAll('.phone-more button')
        .find((button) => button.text() === 'Game Log')
        .trigger('click');
    expect(tabs[4].attributes('aria-current')).toBe('page');
    expect(app.get('#phone-log-tools').isVisible()).toBe(false);
    await app.get('.phone-files').trigger('click');
    expect(app.get('#phone-log-tools').isVisible()).toBe(true);
    await back();
    expect(app.get('.phone-files').attributes('aria-expanded')).toBe('false');
    await back();
    expect(app.get('.phone-more').isVisible()).toBe(true);
    await back();
    expect(tabs[0].attributes('aria-current')).toBe('page');
    expect(mocks.call).not.toHaveBeenCalledWith('minimize');
    await back();
    expect(mocks.call).toHaveBeenLastCalledWith('minimize');
});

test('profile and library stay available from a main tab when sync fails', async () => {
    const app = renderLayout();
    await app.findAll('.phone-tabs button')[1].trigger('click');
    window.dispatchEvent(new CustomEvent('vrcx:sync', { detail: ' !' }));
    await nextTick();
    expect(app.get('.phone-library').attributes('data-status')).toBe('!');
    await app.get('.phone-library').trigger('click');
    expect(mocks.call).toHaveBeenLastCalledWith('library');
    await app.get('.phone-account').trigger('click');
    expect(mocks.profile).toHaveBeenCalledWith('usr_demo');
});

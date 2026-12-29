import { afterEach, expect, it, vi } from 'vitest';
import { flushPromises, mount } from '@vue/test-utils';
import MobileSync from '../MobileSync.vue';
import { request } from '@/services/request';

vi.mock('@/services/request', () => ({ request: vi.fn() }));
vi.mock('qrcode', () => ({ default: { toDataURL: async () => 'data:image/png,' } }));
vi.mock('@/stores', () => ({
    useUserStore: () => ({ currentUser: { id: 'usr_1', displayName: 'Alex' } }),
    useAuthStore: () => ({ handleLogoutEvent: vi.fn() })
}));
vi.mock('@/coordinators/mobileSync', () => ({ refreshMobileMemos: vi.fn() }));
vi.mock('@/components/ui/button', () => ({ Button: { template: '<button><slot /></button>' } }));
vi.mock('../SettingsGroup.vue', () => ({ default: { template: '<section><slot /></section>' } }));

afterEach(() => {
    vi.unstubAllGlobals();
    vi.clearAllMocks();
});

it('opens an outbound Docker link and disconnects without starting a local listener', async () => {
    let active = false;
    const app = {
        MobileSyncInfo: async () => JSON.stringify({
            addresses: [], hub: active, code: active ? 'vrcx3|192.168.10.11' : '', status: 'Server connected'
        }),
        ConnectSyncHub: vi.fn(async () => (active = true)),
        SyncHubNow: vi.fn(),
        ForgetSyncHub: vi.fn(async () => (active = false))
    };
    vi.stubGlobal('AppApi', app);
    const wrapper = mount(MobileSync);
    try {
        await flushPromises();
        const click = async (label) => {
            await wrapper.findAll('button').find((b) => b.text() === label).trigger('click');
            await flushPromises();
        };
        await wrapper.get('input[type=password]').setValue('vrcx3|192.168.10.11');
        await click('Connect and merge');
        expect(app.ConnectSyncHub).toHaveBeenCalledWith('vrcx3|192.168.10.11', 'usr_1');
        expect(wrapper.text()).toContain('Server connected');
        await click('Sync now');
        expect(app.SyncHubNow).toHaveBeenCalledOnce();
        await click('Disconnect and forget');
        expect(app.ForgetSyncHub).toHaveBeenCalledWith('usr_1');
        expect(wrapper.text()).toContain('Connect and merge');
    } finally {
        wrapper.unmount();
    }
});

it.each([
    ['Approve matching code', true, true],
    ['Dismiss', true, false],
    ['Approve matching code', false, false]
])('requires explicit approval and a live request (%s, live=%s)', async (action, live, approve) => {
    const take = vi.fn().mockResolvedValue(live);
    vi.stubGlobal('AppApi', {
        MobileSyncInfo: async () => JSON.stringify({ addresses: ['192.168.1.1'], code: 'vrcx2|192.168.1.1', login: 'ABC123XY' }),
        TakeMobileLogin: take
    });
    const wrapper = mount(MobileSync);
    try {
        await flushPromises();
        expect(wrapper.text()).toContain('ABC123XY');
        expect(request).not.toHaveBeenCalled();
        await wrapper.findAll('button').find((b) => b.text() === action).trigger('click');
        await flushPromises();
        expect(take).toHaveBeenCalledWith('usr_1', 'ABC123XY');
        if (approve) {
            expect(request).toHaveBeenCalledWith('auth/device/approve', {
                method: 'POST',
                params: { userCode: 'ABC123XY' }
            });
        } else expect(request).not.toHaveBeenCalled();
    } finally {
        wrapper.unmount();
    }
});

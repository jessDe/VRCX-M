import { afterEach, expect, test, vi } from 'vitest';
import { createPinia, setActivePinia } from 'pinia';
import { useLaunchStore } from '@/stores/launch';

vi.mock('vue-i18n', () => ({ useI18n: () => ({ t: (key) => key }) }));
vi.mock('@/api', () => ({ instanceRequest: {} }));
vi.mock('@/shared/utils', () => ({ parseLocation: vi.fn() }));
vi.mock('@/services/watchState', () => ({ watchState: {} }));
vi.mock('@/services/config', () => ({ default: {} }));

afterEach(() => {
    delete window.vrcxMobile;
});

test('phone launches go through the native sheet without opening the PC dialog', async () => {
    setActivePinia(createPinia());
    const call = vi.fn();
    window.vrcxMobile = { call };
    const store = useLaunchStore();
    const room = 'wrld_4432ea9b-729c-46e3-8eaf-846aa0a37fdd:12345';
    await Promise.all([store.showLaunchDialog(room, 'abc'), store.showLaunchDialog(room, 'abc')]);
    await store.tryOpenInstanceInVrc(room, 'xyz');
    await store.launchGame(room, '', true, '--desktop-argument');
    await store.showLaunchDialog('');
    expect(call.mock.calls).toEqual([
        ['launch', room, 'abc'],
        ['launch', room, 'xyz'],
        ['launch', room, ''],
        ['launch', '', null]
    ]);
    expect(store.launchDialogData.visible).toBe(false);
    expect(store.isOpeningInstance).toBe(false);
});

test('desktop keeps its own launch dialog', async () => {
    setActivePinia(createPinia());
    const store = useLaunchStore();
    await store.showLaunchDialog('world:instance', 'abc');
    expect(store.launchDialogData).toMatchObject({ visible: true, tag: 'world:instance', shortName: 'abc' });
});

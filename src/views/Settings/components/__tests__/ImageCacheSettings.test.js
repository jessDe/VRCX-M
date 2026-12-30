import { enableAutoUnmount, flushPromises, mount } from '@vue/test-utils';
import { afterEach, expect, test, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import en from '@/localization/en.json';
import ImageCacheSettings from '../ImageCacheSettings.vue';

enableAutoUnmount(afterEach);
afterEach(() => vi.unstubAllGlobals());

const response = (usedBytes, limitMiB) => JSON.stringify({ usedBytes, limitMiB, maxMiB: 10240 });

async function openSettings() {
    const api = {
        GetImageCacheUsage: vi.fn().mockResolvedValue(response(4096, 128)),
        SetImageCacheLimit: vi.fn().mockImplementation(async (limit) => response(2 * 1048576, limit))
    };
    vi.stubGlobal('AppApi', api);
    const i18n = createI18n({ legacy: false, locale: 'en', messages: { en } });
    const wrapper = mount(ImageCacheSettings, { global: { plugins: [i18n] } });
    await flushPromises();
    return { wrapper, api, input: wrapper.get('input'), save: wrapper.get('button[type="submit"]') };
}

test('refreshing usage preserves edits and saving a lower limit still shows all stored images', async () => {
    const { wrapper, api, input, save } = await openSettings();
    expect(wrapper.text()).toContain('4 KiB of 128 MiB used');
    expect(input.element.value).toBe('128');
    expect(save.element.disabled).toBe(true);
    await input.setValue('1');
    api.GetImageCacheUsage.mockResolvedValue(response(2 * 1048576, 128));
    await wrapper.get('button[aria-label="Refresh"]').trigger('click');
    await flushPromises();
    expect(wrapper.text()).toContain('2.0 MiB of 128 MiB used');
    expect(input.element.value).toBe('1');
    expect(save.element.disabled).toBe(false);
    await wrapper.get('form').trigger('submit');
    await flushPromises();
    expect(api.SetImageCacheLimit).toHaveBeenCalledWith(1);
    expect(wrapper.text()).toContain('2.0 MiB of 1 MiB used');
    expect(wrapper.get('[role="progressbar"]').attributes('aria-valuenow')).toBe('100');
    expect(save.element.disabled).toBe(true);
});

test('invalid limits cannot be saved and zero pauses caching without hiding usage', async () => {
    const { wrapper, api, input, save } = await openSettings();
    for (const invalid of ['', '-1', '1.5', '10241']) {
        await input.setValue(invalid);
        expect(save.element.disabled).toBe(true);
        await wrapper.get('form').trigger('submit');
    }
    expect(api.SetImageCacheLimit).not.toHaveBeenCalled();
    await input.setValue('0');
    await wrapper.get('form').trigger('submit');
    await flushPromises();
    expect(api.SetImageCacheLimit).toHaveBeenCalledWith(0);
    expect(wrapper.text()).toContain('Disk cache off · 2.0 MiB stored');
    expect(wrapper.find('[role="progressbar"]').exists()).toBe(false);
});

test('a failed save keeps the previous limit and lets the user retry', async () => {
    const { wrapper, api, input, save } = await openSettings();
    api.SetImageCacheLimit.mockRejectedValueOnce(new Error('Disk unavailable'));
    await input.setValue('10240');
    await wrapper.get('form').trigger('submit');
    await flushPromises();
    expect(wrapper.get('[role="alert"]').text()).toContain('Couldn’t save');
    expect(wrapper.text()).toContain('4 KiB of 128 MiB used');
    expect(input.element.value).toBe('10240');
    expect(save.element.disabled).toBe(false);
});

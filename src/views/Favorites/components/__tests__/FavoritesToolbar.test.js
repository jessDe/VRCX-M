import { afterEach, expect, test, vi } from 'vitest';
import { enableAutoUnmount, mount } from '@vue/test-utils';
import { i18n } from '@/plugins/i18n';
import FavoritesToolbar from '../FavoritesToolbar.vue';

enableAutoUnmount(afterEach);
afterEach(() => vi.unstubAllGlobals());

test('mobile group picker returns to favorites when typing a query', async () => {
    vi.stubGlobal('vrcxMobile', {});
    const toolbar = mount(FavoritesToolbar, { global: { plugins: [i18n] } });
    const toggle = toolbar.get('.favorites-groups-toggle');
    expect(toggle.attributes('aria-expanded')).toBe('false');
    await toggle.trigger('click');
    expect(toggle.attributes('aria-expanded')).toBe('true');

    await toolbar.get('input').setValue('lake');
    expect(toggle.attributes('aria-expanded')).toBe('false');
    expect(toolbar.emitted('update:groupsOpen')).toEqual([[true], [false]]);
    expect(toolbar.emitted('search')).toHaveLength(1);
});

test('desktop keeps the splitter without a mobile group picker', () => {
    const toolbar = mount(FavoritesToolbar, { global: { plugins: [i18n] } });
    expect(toolbar.find('.favorites-groups-toggle').exists()).toBe(false);
});

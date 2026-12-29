import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { enableAutoUnmount, mount } from '@vue/test-utils';
import { nextTick, reactive, ref } from 'vue';

const mocks = vi.hoisted(() => ({
    setQuery: vi.fn(),
    historyResults: [],
    highlightedElement: null,
    filterState: null,
    allItemsEntries: [
        ['a', {}],
        ['b', {}]
    ],
    allGroupsEntries: [['g1', {}]]
}));

vi.mock('@/components/ui/command', () => ({
    useCommand: () => ({
        filterState: mocks.filterState,
        allItems: ref(new Map(mocks.allItemsEntries)),
        allGroups: ref(new Map(mocks.allGroupsEntries))
    })
}));

vi.mock('reka-ui', () => ({
    injectListboxRootContext: () => ({ highlightedElement: mocks.highlightedElement })
}));

vi.mock('../../stores/quickSearch', () => ({
    useQuickSearchStore: () => ({
        setQuery: mocks.setQuery,
        historyResults: mocks.historyResults
    })
}));

import QuickSearchSync from '../QuickSearchSync.vue';

enableAutoUnmount(afterEach);

describe('QuickSearchSync.vue', () => {
    beforeEach(() => {
        mocks.setQuery.mockClear();
        mocks.historyResults = [];
        mocks.highlightedElement = ref(null);
        mocks.filterState = reactive({
            search: '',
            filtered: { items: new Map(), count: 0, groups: new Set() }
        });
    });

    it('clears only the automatic highlight when history is shown', async () => {
        mocks.historyResults = [{ id: 'a' }];
        mount(QuickSearchSync);

        const item = document.createElement('div');
        mocks.highlightedElement.value = item;
        await nextTick();
        expect(mocks.highlightedElement.value).toBeNull();

        mocks.highlightedElement.value = item;
        await nextTick();
        expect(mocks.highlightedElement.value).toBe(item);
    });

    it('syncs query and keeps hint groups/items visible when query length < 2', async () => {
        mount(QuickSearchSync);

        mocks.filterState.search = 'a';
        await nextTick();
        await nextTick();

        expect(mocks.setQuery).toHaveBeenCalledWith('a');
        expect(mocks.filterState.filtered.count).toBe(2);
        expect(mocks.filterState.filtered.items.get('a')).toBe(1);
        expect(mocks.filterState.filtered.groups.has('g1')).toBe(true);
    });

    it('overrides Command filter for longer queries so Worker results are not hidden', async () => {
        mount(QuickSearchSync);

        mocks.filterState.search = 'rene';
        await nextTick();
        await nextTick();

        expect(mocks.setQuery).toHaveBeenCalledWith('rene');
        expect(mocks.filterState.filtered.count).toBe(2);
        expect(mocks.filterState.filtered.items.get('a')).toBe(1);
        expect(mocks.filterState.filtered.items.get('b')).toBe(1);
        expect(mocks.filterState.filtered.groups.has('g1')).toBe(true);
    });
});

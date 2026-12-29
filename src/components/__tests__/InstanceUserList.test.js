import { mount } from '@vue/test-utils';
import { nextTick } from 'vue';
import { afterEach, expect, test, vi } from 'vitest';

import InstanceUserList from '../InstanceUserList.vue';
import { clearInstanceTimers, instanceEpoch, setInstanceTimers } from '../../services/instanceTimers';
import { compareByLocationAt, compareByTimeInInstance } from '../../shared/utils/compare';

vi.mock('../../coordinators/userCoordinator', () => ({ showUserDialog: vi.fn() }));
vi.mock('../../composables/useUserDisplay', () => ({
    useUserDisplay: () => ({ userImage: () => '', userStatusClass: () => '' })
}));
vi.mock('vue-i18n', () => ({ useI18n: () => ({ t: (key) => key }) }));
vi.mock('@/components/IconFrame.vue', () => ({ default: { template: '<i />' } }));

const user = { id: 'usr_alice', location: 'wrld_one:12~hidden(usr_host)', $location_at: 490000 };
const person = { UserId: user.id, Location: user.location, Since: 100000 };
const snapshot = { Account: 'usr_me', Now: 300000, People: [person] };

afterEach(clearInstanceTimers);

test('an open instance card reacts to Docker arrival, travel, changes and removal', async () => {
    const wrapper = mount(InstanceUserList, {
        props: { users: [user] },
        global: {
            stubs: {
                Avatar: true,
                Spinner: true,
                TooltipWrapper: true,
                Timer: { props: ['epoch'], template: '<span data-time>{{ epoch }}</span>' }
            }
        }
    });
    const read = () => wrapper.get('[data-time]').text();
    expect(read()).toBe('490000');
    setInstanceTimers(snapshot, 'usr_me', 500000);
    await nextTick();
    expect(read()).toBe('300000');
    await wrapper.setProps({ users: [{ ...user, location: 'traveling', $travelingToTime: 510000 }] });
    expect(read()).toBe('510000');
    await wrapper.setProps({ users: [{ ...user, location: 'wrld_one:12~hidden(usr_other)', $location_at: 520000 }] });
    expect(read()).toBe('520000');
    await wrapper.setProps({ users: [user] });
    setInstanceTimers({ ...snapshot, People: [] }, 'usr_me', 530000);
    await nextTick();
    expect(read()).toBe('490000');
    wrapper.unmount();
});

test('a late UI uses time of receipt and exact instance without changing local history', () => {
    setInstanceTimers(snapshot, 'usr_me', 500000);
    expect(instanceEpoch(user)).toBe(300000);
    expect(instanceEpoch({ ...user, location: 'private' })).toBe(user.$location_at);
    expect(instanceEpoch({ ...user, id: 'usr_different' })).toBe(user.$location_at);
    const other = { $location_at: 400000 };
    expect(compareByLocationAt(user, other)).toBeLessThan(0);
    expect(compareByTimeInInstance({ ref: user }, { ref: other })).toBeGreaterThan(0);
    clearInstanceTimers();
    expect(instanceEpoch(user)).toBe(490000);
});

test('ignore malformed times, hidden locations and other accounts', () => {
    setInstanceTimers(snapshot, 'usr_other', 500000);
    expect(instanceEpoch(user)).toBe(490000);
    for (const invalid of [{ Since: -1 }, { Since: 300001 }, { Since: null }, { Location: 'private' }]) {
        setInstanceTimers({ ...snapshot, People: [{ ...person, ...invalid }] }, 'usr_me', 500000);
        expect(instanceEpoch({ ...user, location: invalid.Location ?? user.location })).toBe(490000);
    }
});

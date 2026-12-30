import { afterEach, beforeEach, describe, expect, test, vi } from 'vitest';
import { dockerAccount, dockerPaused } from '../../services/docker';
import { setFeedRecorder } from '../../services/feedRecorder';

const mocks = vi.hoisted(() => ({
    userStore: {
        currentUser: { id: 'usr_me' },
        userDialog: { visible: false, id: '', isFriend: true }
    },
    friendStore: {
        friendLog: new Map(),
        deleteFriend: vi.fn()
    },
    rows: [],
    addFriendLogHistory: vi.fn(),
    setFriendLogCurrent: vi.fn(),
    queueFriendLogNoty: vi.fn(),
    addEntry: vi.fn(),
    notifyMenu: vi.fn(),
    removeFriendSearchIndex: vi.fn(),
    getFriendStatus: vi.fn(() => new Promise(() => {}))
}));

vi.mock('../../plugins/i18n', () => ({ i18n: { global: { t: (key) => key } } }));
vi.mock('../../services/database', () => ({ database: mocks }));
vi.mock('../../services/config', () => ({ default: {} }));
vi.mock('../../services/watchState', () => ({ watchState: { isFriendsLoaded: true } }));
vi.mock('../../shared/utils', () => ({ getNameColour: vi.fn() }));
vi.mock('../../api', () => ({
    friendRequest: { getFriendStatus: (...args) => mocks.getFriendStatus(...args) },
    userRequest: {}
}));
vi.mock('../favoriteCoordinator', () => ({ handleFavoriteDelete: vi.fn() }));
vi.mock('../searchIndexCoordinator', () => ({
    removeFriendSearchIndex: (...args) => mocks.removeFriendSearchIndex(...args),
    syncFriendSearchIndex: vi.fn()
}));
vi.mock('../../stores/user', () => ({ useUserStore: () => mocks.userStore }));
vi.mock('../../stores/friend', () => ({ useFriendStore: () => mocks.friendStore }));
vi.mock('../../stores/settings/appearance', () => ({ useAppearanceSettingsStore: () => ({}) }));
vi.mock('../../stores/modal', () => ({ useModalStore: () => ({}) }));
vi.mock('../../stores/notification', () => ({ useNotificationStore: () => mocks }));
vi.mock('../../stores/sharedFeed', () => ({ useSharedFeedStore: () => mocks }));
vi.mock('../../stores/ui', () => ({ useUiStore: () => mocks }));
vi.mock('pinia', () => ({ storeToRefs: () => ({ friendLogTable: { value: { data: mocks.rows } } }) }));

import { handleFriendDelete, updateFriendship } from '../friendRelationshipCoordinator';

const args = (userId) => ({ params: { userId } });

describe.each(['desktop', 'mobile'])('updateFriendship on %s', (platform) => {
    function pair(account) {
        if (platform === 'mobile') window.vrcxMobile = { serverAccount: account };
        else dockerAccount.value = account;
    }

    afterEach(() => {
        delete window.vrcxMobile;
        dockerAccount.value = '';
        dockerPaused.value = false;
        setFeedRecorder();
    });

    beforeEach(() => {
        vi.clearAllMocks();
        mocks.userStore.currentUser.id = 'usr_me';
        mocks.rows.length = 0;
        mocks.friendStore.friendLog = new Map([['usr_a', { displayName: 'A', trustLevel: 'User' }]]);
    });

    test('Docker owns name and trust changes even when its live feed is disconnected', async () => {
        pair('usr_me');
        dockerPaused.value = true;
        setFeedRecorder();
        updateFriendship({ id: 'usr_a', displayName: 'B', $trustLevel: 'Known User' });
        await Promise.resolve();
        const latest = { displayName: 'B', trustLevel: 'Known User' };
        expect(mocks.friendStore.friendLog.get('usr_a')).toMatchObject(latest);
        expect(mocks.setFriendLogCurrent).toHaveBeenLastCalledWith(expect.objectContaining(latest));
        expect(mocks.addFriendLogHistory).not.toHaveBeenCalled();
        expect(mocks.rows).toHaveLength(0);
        expect(mocks.queueFriendLogNoty).not.toHaveBeenCalled();
        expect(mocks.addEntry).not.toHaveBeenCalled();
        expect(mocks.notifyMenu).not.toHaveBeenCalled();
    });

    test('a different Docker account or a sync-only feed lease does not disable standalone history', async () => {
        pair('usr_other');
        setFeedRecorder('usr_me', Date.now() + 10000);
        mocks.addFriendLogHistory.mockResolvedValueOnce(11).mockResolvedValueOnce(12);
        updateFriendship({ id: 'usr_a', displayName: 'B', $trustLevel: 'Known User' });
        await Promise.resolve();
        expect(mocks.rows.map((row) => row.type)).toEqual(['DisplayName', 'TrustLevel']);
    });

    test('does not publish an in-flight local insert after the account switches to Docker', async () => {
        mocks.addFriendLogHistory.mockResolvedValueOnce(13);
        updateFriendship({ id: 'usr_a', displayName: 'B', $trustLevel: 'User' });
        pair('usr_me');
        await Promise.resolve();
        expect(mocks.rows).toHaveLength(0);
        expect(mocks.queueFriendLogNoty).not.toHaveBeenCalled();
    });

    test('advances the baseline without publishing duplicate profile changes', async () => {
        mocks.addFriendLogHistory.mockResolvedValue(0);
        const user = { id: 'usr_a', displayName: 'B', $trustLevel: 'Known User' };
        updateFriendship(user);
        updateFriendship(user);
        await Promise.resolve();
        expect(mocks.addFriendLogHistory).toHaveBeenCalledTimes(2);
        expect(mocks.friendStore.friendLog.get('usr_a')).toMatchObject({ displayName: 'B', trustLevel: 'Known User' });
        expect(mocks.setFriendLogCurrent).toHaveBeenCalled();
        expect(mocks.rows).toHaveLength(0);
        expect(mocks.queueFriendLogNoty).not.toHaveBeenCalled();
        expect(mocks.addEntry).not.toHaveBeenCalled();
        expect(mocks.notifyMenu).not.toHaveBeenCalled();
    });

    test('publishes the accepted change only and keeps its row ID', async () => {
        mocks.addFriendLogHistory.mockResolvedValueOnce(0).mockResolvedValueOnce(9);
        updateFriendship({ id: 'usr_a', displayName: 'B', $trustLevel: 'Known User' });
        await Promise.resolve();
        expect(mocks.rows).toEqual([expect.objectContaining({ type: 'TrustLevel', rowId: 9 })]);
        expect(mocks.queueFriendLogNoty).toHaveBeenCalledTimes(1);
        expect(mocks.addEntry).toHaveBeenCalledTimes(1);
        expect(mocks.notifyMenu).toHaveBeenCalledTimes(1);
    });

    test('does not publish a delayed insert under another account', async () => {
        mocks.addFriendLogHistory.mockResolvedValueOnce(10);
        updateFriendship({ id: 'usr_a', displayName: 'B', $trustLevel: 'User' });
        mocks.userStore.currentUser.id = 'usr_other';
        await Promise.resolve();
        mocks.userStore.currentUser.id = 'usr_me';
        expect(mocks.rows).toHaveLength(0);
        expect(mocks.queueFriendLogNoty).not.toHaveBeenCalled();
    });
});

describe('handleFriendDelete', () => {
    beforeEach(() => {
        vi.clearAllMocks();
        mocks.userStore.userDialog = { visible: false, id: '', isFriend: true };
        mocks.friendStore.friendLog = new Map([['usr_a', { userId: 'usr_a', displayName: 'A' }]]);
    });

    test('removes the friend even when no UserDialog is open', () => {
        handleFriendDelete(args('usr_a'));

        expect(mocks.friendStore.deleteFriend).toHaveBeenCalledWith('usr_a');
        expect(mocks.removeFriendSearchIndex).toHaveBeenCalledWith('usr_a');
        expect(mocks.getFriendStatus).toHaveBeenCalledWith({ userId: 'usr_a', currentUserId: 'usr_me' });
        expect(mocks.userStore.userDialog.isFriend).toBe(true);
    });

    test("removes the friend but leaves another user's open dialog untouched", () => {
        mocks.userStore.userDialog = { visible: true, id: 'usr_b', isFriend: true };
        handleFriendDelete(args('usr_a'));

        expect(mocks.friendStore.deleteFriend).toHaveBeenCalledWith('usr_a');
        expect(mocks.removeFriendSearchIndex).toHaveBeenCalledWith('usr_a');
        expect(mocks.getFriendStatus).toHaveBeenCalled();
        expect(mocks.userStore.userDialog.isFriend).toBe(true);
    });

    test("removes the friend and marks the user's open dialog as not a friend", () => {
        mocks.userStore.userDialog = { visible: true, id: 'usr_a', isFriend: true };
        handleFriendDelete(args('usr_a'));

        expect(mocks.friendStore.deleteFriend).toHaveBeenCalledWith('usr_a');
        expect(mocks.removeFriendSearchIndex).toHaveBeenCalledWith('usr_a');
        expect(mocks.getFriendStatus).toHaveBeenCalled();
        expect(mocks.userStore.userDialog.isFriend).toBe(false);
    });
});

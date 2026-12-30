import { getLocalWorldFavorites, getLocalFriendFavorites, getLocalAvatarFavorites } from './favoriteCoordinator';
import { useGameLogStore } from '../stores/gameLog';
import { useFeedStore } from '../stores/feed';
import { useFriendStore } from '../stores/friend';

// Refresh local views only. Historical rows must never replay live notifications.
export async function refreshMergedData() {
    await Promise.all([getLocalWorldFavorites(), getLocalAvatarFavorites(), getLocalFriendFavorites()]);
    const log = useGameLogStore();
    if (log.sessionsViewMode === 'sessions') await log.loadSessionsSegments();
    else await log.gameLogTableLookup();
    await useFeedStore().feedTableLookup();
    if (!window.vrcxMobile || window.vrcxMobile.serverAccount) await useFriendStore().initFriendLogHistoryTable();
}

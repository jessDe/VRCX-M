import { getUserMemo } from './memoCoordinator';
import { refreshMergedData } from './refreshMergedData';
import { setFeedRecorder } from '../services/feedRecorder';

let timer;

/**
 * Keep the cached nickname and friend search index in sync after phone edits.
 *
 * @param {boolean} enabled
 */
export function refreshMobileMemos(enabled) {
    if (!enabled) {
        clearInterval(timer);
        timer = undefined;
        setFeedRecorder();
    } else if (!timer) {
        const poll = async () => {
            let ids;
            try {
                ids = JSON.parse(await AppApi.MobileSyncChanges());
            } catch {
                if (timer === current) setFeedRecorder();
                return;
            }
            if (timer !== current) return;
            const owner = ids.find((id) => id.startsWith('@feed:'));
            // The native hub also expires its confirmation if a sync is missed.
            setFeedRecorder(owner?.slice(6), Date.now() + 12000);
            for (const id of ids) {
                if (id.startsWith('@feed:')) continue;
                if (id === '@history') await refreshMergedData();
                else await getUserMemo(id);
            }
        };
        const current = setInterval(poll, 5000);
        timer = current;
        void poll();
    }
}

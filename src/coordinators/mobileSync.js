import { getUserMemo } from './memoCoordinator';
import { refreshMergedData } from './refreshMergedData';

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
    } else if (!timer) {
        timer = setInterval(async () => {
            const ids = JSON.parse(await AppApi.MobileSyncChanges());
            for (const id of ids) {
                if (id === '@history') await refreshMergedData();
                else await getUserMemo(id);
            }
        }, 5000);
    }
}

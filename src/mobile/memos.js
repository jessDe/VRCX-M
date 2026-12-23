import { toast } from 'vue-sonner';
import { database } from '@/services/database';
import { getAllUserMemos } from '@/coordinators/memoCoordinator';

// Reuse the PC memo editors. With a matching pairing, the encrypted library
// is authoritative and no copy of those memos is written to client SQLite.
export async function initMemos(call) {
    let paired = await call('memos');
    const opened = new Map();
    const localList = database.getAllUserMemos;
    database.getAllUserMemos = () =>
        paired
            ? Object.entries(paired)
                  .filter(([id]) => id.startsWith('usr_'))
                  .map(([userId, memo]) => ({ userId, memo }))
            : localList();

    window.addEventListener('vrcx:library', async () => {
        paired = await call('memos');
        await getAllUserMemos();
    });

    for (const [type, field] of [
        ['User', 'userId'],
        ['World', 'worldId'],
        ['Avatar', 'avatarId']
    ]) {
        const get = type === 'Avatar' ? 'getAvatarMemoDB' : 'get' + type + 'Memo';
        const set = 'set' + type + 'Memo';
        const remove = 'delete' + type + 'Memo';
        const local = { get: database[get], set: database[set], remove: database[remove] };
        database[get] = async (id) => {
            opened.set(id, paired ? (paired[id] ?? '') : null);
            return paired ? { [field]: id, memo: paired[id] ?? '' } : local.get(id);
        };
        async function save(id, text, fallback) {
            const previous = opened.has(id) ? opened.get(id) : paired ? (paired[id] ?? '') : null;
            if (!paired && previous === null) return fallback();
            try {
                if (!paired || previous === null)
                    throw new Error('Pairing changed. Reopen this record before editing.');
                await call('memo', id, previous, text);
                paired[id] = text;
                opened.set(id, text);
            } catch (error) {
                toast.error(error.message);
                // User saves are awaited by the PC coordinator. Abort its cache update on error.
                if (type === 'User') throw error;
            }
        }
        database[set] = (item) => save(item[field], item.memo, () => local.set(item));
        database[remove] = (id) => save(id, '', () => local.remove(id));
    }
}

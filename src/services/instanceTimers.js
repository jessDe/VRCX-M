import { shallowRef } from 'vue';

// Keep Docker's observation separate from game logs and local Feed bookkeeping.
// The same snapshot can arrive before or after a user is loaded into the UI.
const instances = shallowRef(new Map());

export function clearInstanceTimers() {
    instances.value = new Map();
}

export function setInstanceTimers(snapshot, account, receivedAt = Date.now()) {
    if (
        !account ||
        snapshot?.Account !== account ||
        !Number.isSafeInteger(snapshot.Now) ||
        snapshot.Now <= 0 ||
        !Number.isSafeInteger(receivedAt) ||
        !Array.isArray(snapshot.People)
    ) {
        return;
    }

    const next = new Map();
    for (const person of snapshot.People) {
        if (
            !person ||
            typeof person.UserId !== 'string' ||
            person.UserId === account ||
            typeof person.Location !== 'string' ||
            !/^wrld_[^:]+:.+/.test(person.Location) ||
            !Number.isSafeInteger(person.Since) ||
            person.Since <= 0 ||
            person.Since > snapshot.Now
        ) {
            continue;
        }
        // Anchor server elapsed time to receipt on this device, even when the
        // clocks differ or the WebView takes several seconds to mount.
        const epoch = receivedAt - (snapshot.Now - person.Since);
        if (epoch > 0) next.set(person.UserId, { tag: person.Location, epoch });
    }
    instances.value = next;
}

export function instanceEpoch(user) {
    const entry = instances.value.get(user?.id);
    const location = user?.location ?? user?.$location?.tag;
    return entry && entry.tag === location ? entry.epoch : user?.$location_at;
}

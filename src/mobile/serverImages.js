// Docker owns the persistent cache. Keep a short scroll buffer per WebView
// so recycled rows, backgrounds and previews can share one bridge transfer.
export function createServerImageLoader(call) {
    const cache = new Map();
    const pending = new Map();
    let size = 0;
    const maxSize = 12 * 1024 * 1024;

    return function load(url) {
        const cached = cache.get(url);
        if (cached) {
            if (cached.expires > Date.now()) return Promise.resolve(cached.data);
            size -= cached.data.length;
            cache.delete(url);
        }
        if (!pending.has(url)) {
            const task = call('serverImage', url)
                .then((data) => {
                    if (!data?.startsWith('data:image/')) throw new Error('Invalid image from Docker');
                    if (data.length <= maxSize) {
                        while (size + data.length > maxSize) {
                            const first = cache.keys().next().value;
                            size -= cache.get(first).data.length;
                            cache.delete(first);
                        }
                        cache.set(url, { data, expires: Date.now() + 60000 });
                        size += data.length;
                    }
                    return data;
                })
                .finally(() => pending.delete(url));
            pending.set(url, task);
        }
        return pending.get(url);
    };
}

// Route both Vue-bound images and detached Image() preloads through the
// paired host before the first component is mounted.
export function installServerImages(call) {
    const policy = document.createElement('meta');
    policy.httpEquiv = 'Content-Security-Policy';
    const local = "'self' app://0.0.0.1 blob: data:";
    policy.content = `img-src ${local}; media-src ${local}; connect-src ${local}`;
    document.head.append(policy);

    const load = createServerImageLoader(call);
    const assigned = new WeakMap();
    const proto = HTMLImageElement.prototype;
    const src = Object.getOwnPropertyDescriptor(proto, 'src');
    const setAttribute = proto.setAttribute;
    const removeAttribute = proto.removeAttribute;

    function assign(url) {
        assigned.delete(this);
        if (!/^https:\/\//i.test(url)) {
            src.set.call(this, url);
            return;
        }
        removeAttribute.call(this, 'src');
        assigned.set(this, url);
        load(url).then(
            (data) => {
                if (assigned.get(this) === url) src.set.call(this, data);
            },
            () => {
                if (assigned.get(this) === url) this.dispatchEvent(new Event('error'));
            }
        );
    }

    Object.defineProperty(proto, 'src', { ...src, set: assign });
    proto.setAttribute = function (name, value) {
        if (name.toLowerCase() === 'src') assign.call(this, value);
        else setAttribute.call(this, name, value);
    };
    proto.removeAttribute = function (name) {
        if (name.toLowerCase() === 'src') assigned.delete(this);
        removeAttribute.call(this, name);
    };
    return load;
}

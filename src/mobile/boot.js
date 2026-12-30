// Install the transport before importing the PC entry and its module-level stores.
const pending = new Map();
let sequence = 0;
let nonce;

function call(method, ...args) {
    return new Promise((resolve, reject) => {
        const id = ++sequence;
        const timer = setTimeout(
            () => {
                pending.delete(id);
                reject(new Error('Mobile request timed out'));
            },
            ['launch', 'watchLogs', 'importLog'].includes(method) ? 600000 : 60000
        );
        pending.set(id, { resolve, reject, timer });
        // SQLite named parameters must be present even when a VRChat field is missing.
        const payload = JSON.stringify({ nonce, id, method, args }, (_, value) => value ?? null);
        window.HybridWebView.SendRawMessage(payload);
    });
}

window.addEventListener('HybridWebViewMessageReceived', ({ detail }) => {
    const message = JSON.parse(detail.message);
    if (message.event) {
        window.dispatchEvent(new CustomEvent('vrcx:' + message.event, { detail: message.value }));
        return;
    }
    const job = pending.get(message.id);
    if (!job) return;
    clearTimeout(job.timer);
    pending.delete(message.id);
    if (message.error) job.reject(new Error(message.error));
    else job.resolve(message.value);
});

document.addEventListener(
    'click',
    (event) => {
        const link = event.target.closest?.('a[href]');
        if (!link || link.getAttribute('href').startsWith('#')) return;
        event.preventDefault();
        if (link.protocol === 'https:') void call('open', link.href);
    },
    true
);

window.startVrcx = async (key) => {
    delete window.startVrcx;
    nonce = key;
    try {
        const { install } = await import('./platform.js');
        const serverAccount = await call('serverAccount');
        install(call, serverAccount);
        if (serverAccount) {
            const { installServerImages } = await import('./serverImages.js');
            window.vrcxMobile.serverImage = installServerImages(call);
        }
        const { appReady } = await import('../app.js');
        await appReady;
    } catch (error) {
        console.error('VRCX startup', error);
        await call('failed');
    }
};
window.HybridWebView.SendRawMessage('ready');

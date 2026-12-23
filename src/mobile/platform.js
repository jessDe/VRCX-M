import { defineAsyncComponent } from 'vue';

export function install(call) {
    window.vrcxMobile = {
        call,
        initMemos: async () => (await import('./memos.js')).initMemos(call),
        layout: defineAsyncComponent(() => import('./MobileLayout.vue')),
        login: () => import('./Loading.vue')
    };
    const storage = {
        Get: (key) => localStorage.getItem('pc:' + key) ?? '',
        Set: (key, value) => localStorage.setItem('pc:' + key, value),
        Remove: (key) => localStorage.removeItem('pc:' + key),
        GetAll: () =>
            JSON.stringify(
                Object.fromEntries(
                    Object.keys(localStorage)
                        .filter((key) => key.startsWith('pc:'))
                        .map((key) => [key.slice(3), localStorage.getItem(key)])
                )
            ),
        Save: () => {}
    };
    const app = {
        GetVersion: () => VERSION,
        CurrentLanguage: () => navigator.language.split('-')[0],
        CurrentCulture: () => navigator.language,
        GetZoom: () => 1,
        GetColourBulk: (ids) => call('colours', ids),
        GetColourFromUserID: async (id) => (await call('colours', [id]))[id],
        GetVRChatRegistryJson: () => '{}',
        GetVRChatUserModeration: () => [],
        GetClipboard: () => call('clipboard'),
        OpenLink: (url) => call('open', url),
        RestartApplication: () => location.reload()
    };
    const bindings = {
        AppApiElectron: app,
        VRCXStorage: storage,
        LogWatcher: { Get: () => [], GetLogLines: () => [] },
        WebApi: {
            Execute: (options) => call('request', options),
            GetCookies: () => '',
            ClearCookies: () => call('logout')
        },
        SQLite: Object.fromEntries(
            ['Execute', 'ExecuteNonQuery', 'ExecuteInsert'].map((method) => [
                method,
                (sql, params) => call(method, sql, params)
            ])
        )
    };
    window.interopApi = {
        async callDotNetMethod(service, method, args) {
            const fn = bindings[service]?.[method];
            if (typeof fn === 'function') return fn(...args);
            // Desktop background probes (game, SteamVR, IPC, registry) have no mobile host.
            if (/^(Is|Has|Check)/.test(method)) return false;
            if (/^(StartGame|TryOpenInstance|Save|Open|Download|QuitGame|SetStartup)/.test(method)) {
                await call('unsupported');
                return false;
            }
            return '';
        }
    };
}

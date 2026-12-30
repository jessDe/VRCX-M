import { defineAsyncComponent } from 'vue';

import { watchState } from '../services/watchState';

// The native profile check can succeed just before the tunnel drops. These
// two startup reads otherwise leave the UI unmounted or trigger PC logout.
async function request(call, serverAccount, options) {
    const send = () => call('request', options);
    if (!serverAccount || options.method !== 'GET') return send();
    const path = new URL(options.url).pathname;
    const loadingConfig = path === '/api/1/config' && !watchState.isLoggedIn;
    const loadingFriends = path === '/api/1/auth/user/friends' && !watchState.isFriendsLoaded;
    if (!loadingConfig && !loadingFriends) return send();

    // Let this startup read finish in the same web view even on a 401.
    // Other requests still return authentication failures to the native host.
    const startupOptions = { ...options, dockerStartup: true };
    let delay = 2000;
    for (;;) {
        try {
            const reply = await call('request', startupOptions);
            const status = reply.Item1;
            if (status > 0 && status < 500 && ![401, 403, 408, 429].includes(status)) return reply;
        } catch {
            // A bridge timeout during sleep or a network switch is retryable too.
        }
        await new Promise((resolve) => setTimeout(resolve, delay));
        while (document.hidden) {
            await new Promise((resolve) => document.addEventListener('visibilitychange', resolve, { once: true }));
        }
        delay = Math.min(delay * 2, 30000);
    }
}

// WKWebView can deny localStorage on app: pages. Use the same account-scoped
// SQLite connection that configRepository initializes before the stores run.
export function appStorage(call) {
    const params = (key) => ({ '@key': 'pc:' + key });
    return {
        Get: async (key) =>
            (await call('Execute', 'SELECT value FROM configs WHERE key = @key', params(key)))[0]?.[0] ?? '',
        Set: (key, value) =>
            call('ExecuteNonQuery', 'INSERT OR REPLACE INTO configs (key, value) VALUES (@key, @value)', {
                ...params(key),
                '@value': String(value)
            }),
        Remove: (key) => call('ExecuteNonQuery', 'DELETE FROM configs WHERE key = @key', params(key)),
        GetAll: async () =>
            JSON.stringify(
                Object.fromEntries(
                    await call('Execute', "SELECT substr(key, 4), value FROM configs WHERE key GLOB 'pc:*'", null)
                )
            ),
        Save: () => {}
    };
}

export function install(call, serverAccount) {
    const usesAppScheme = location.protocol === 'app:';
    window.vrcxMobile = {
        call,
        serverAccount,
        usesAppScheme,
        translations: import.meta.glob('../localization/*.json', { query: '?raw', eager: true, import: 'default' }),
        initMemos: async () => (await import('./memos.js')).initMemos(call),
        layout: defineAsyncComponent(() => import('./MobileLayout.vue')),
        login: () => import('./Loading.vue')
    };
    const storage = usesAppScheme
        ? appStorage(call)
        : {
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
        GetImageCacheUsage: () => call('imageCache'),
        SetImageCacheLimit: (limitMiB) => call('imageCache', limitMiB),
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
            Execute: (options) => request(call, serverAccount, options),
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

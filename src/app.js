import { VueQueryPlugin } from '@tanstack/vue-query';
import { createApp } from 'vue';

import { i18n, initComponents, initPlugins, initRouter, initSentry } from './plugins';
import { initPiniaPlugins, pinia } from './stores';
import { queryClient } from './queries';

import App from './App.vue';

async function startApp() {
    await initPlugins();
    await initPiniaPlugins();

    const app = createApp(App);
    app.use(pinia).use(i18n).use(VueQueryPlugin, { queryClient });
    initComponents(app);
    initRouter(app);
    await initSentry(app);

    // Let synchronous Vue setup errors reach the same fallback in production.
    app.config.throwUnhandledErrorInProduction = true;
    app.mount('#root');
    app.config.throwUnhandledErrorInProduction = false;
}

// The native mobile host owns its recovery screen. Desktop can fail before Vue mounts.
export const appReady = startApp().catch((error) => {
    if (window.vrcxMobile) throw error;
    showStartupError(error);
});

function showStartupError(error) {
    // Config reads can fail before Vue, translations or the modal store are ready.
    // Never display raw bridge errors, which may contain SQL or private values.
    const message = typeof error === 'string' ? error : error?.message;
    const corrupted = /database disk image is malformed|SQLITE_CORRUPT/i.test(message);
    console.error(corrupted ? 'VRCX startup failed due to SQLite corruption' : 'VRCX startup failed before mount');
    const view = document.createElement('main');
    view.className =
        'fixed inset-0 flex flex-col items-center justify-center-safe gap-4 overflow-auto bg-neutral-900 p-6 text-center text-neutral-50';
    const title = document.createElement('h1');
    title.className = 'text-xl font-semibold';
    title.textContent = corrupted ? 'The VRCX database is damaged' : 'VRCX could not start';
    const detail = document.createElement('p');
    detail.setAttribute('role', 'alert');
    detail.className = 'max-w-md leading-relaxed text-neutral-300';
    detail.textContent = corrupted
        ? 'Quit VRCX completely, including from the system tray. Back up your database before repairing it or restoring a known good backup.'
        : 'Try again. If the problem persists, quit VRCX completely and check the VRCX logs for startup errors.';
    const retry = document.createElement('button');
    retry.type = 'button';
    retry.className = 'cursor-pointer rounded-md bg-neutral-100 px-4 py-2 font-medium text-neutral-900 hover:bg-white';
    retry.textContent = 'Retry startup';
    retry.addEventListener('click', () => location.reload());
    view.append(title, detail, retry);
    (document.getElementById('root') ?? document.body).replaceChildren(view);
}

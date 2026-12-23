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
    app.mount('#root');
}

export const appReady = startApp();

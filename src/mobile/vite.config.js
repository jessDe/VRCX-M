import { resolve } from 'node:path';
import { browserslistToTargets } from 'lightningcss';
import browserslist from 'browserslist';
import desktop from '../vite.config.js';

// Keep the PC plugins, aliases, fonts and version. Never overwrite the CEF bundle.
export default function (env) {
    const config = desktop({ ...env, mode: 'mobile' });
    config.base = '/';
    config.plugins.push({
        name: 'vrcx-mobile-classic-entry',
        transformIndexHtml: {
            order: 'post',
            handler(html) {
                // WKWebView treats app: as an opaque origin. Classic scripts and
                // styles can load locally without CORS. Module scripts cannot.
                const page = html
                    .replace('type="module" crossorigin', 'defer')
                    .replace('rel="stylesheet" crossorigin', 'rel="stylesheet"');
                if (!page.includes('<script defer src="/assets/') || /type="module"|modulepreload|crossorigin/.test(page)) {
                    throw new Error('Expected a classic mobile entry script and local styles without CORS');
                }
                return page;
            }
        }
    });
    Object.assign(config.define, { WINDOWS: 'false', LINUX: 'false', NIGHTLY: 'false' });
    config.css.lightningcss.targets = browserslistToTargets(browserslist('Safari 16.4, Chrome 111'));
    Object.assign(config.build, {
        outDir: resolve(import.meta.dirname, '../../Mobile/wwwroot'),
        target: ['safari16.4', 'chrome111'],
        // WKWebView serves the UI from an app: URL. Avoid a chain of module
        // fetches and preload requests across the custom scheme during startup.
        modulePreload: false,
        cssCodeSplit: false,
        chunkSizeWarningLimit: 7000,
        // Android packaging skips Vite's default hidden .vite directory.
        license: { fileName: 'licenses.md' },
        sourcemap: false,
        rolldownOptions: {
            input: resolve(import.meta.dirname, '../mobile.html'),
            // Resolve theme URLs relative to the document in the classic bundle.
            transform: { define: { 'import.meta.url': 'document.baseURI', 'import.meta.resolve': 'undefined' } },
            output: { strictExecutionOrder: true, codeSplitting: false, format: 'iife' }
        }
    });
    return config;
}

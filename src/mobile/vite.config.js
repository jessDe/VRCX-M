import { resolve } from 'node:path';
import { browserslistToTargets } from 'lightningcss';
import browserslist from 'browserslist';
import desktop from '../vite.config.js';

// Keep the PC plugins, aliases, fonts and version. Never overwrite the CEF bundle.
export default function (env) {
    const config = desktop({ ...env, mode: 'mobile' });
    Object.assign(config.define, { WINDOWS: 'false', LINUX: 'false', NIGHTLY: 'false' });
    config.css.lightningcss.targets = browserslistToTargets(browserslist('Safari 16.4, Chrome 111'));
    Object.assign(config.build, {
        outDir: resolve(import.meta.dirname, '../../Mobile/wwwroot'),
        target: ['safari16.4', 'chrome111'],
        // Android packaging skips Vite's default hidden .vite directory.
        license: { fileName: 'licenses.md' },
        sourcemap: false,
        rolldownOptions: {
            input: resolve(import.meta.dirname, '../mobile.html'),
            output: { strictExecutionOrder: true }
        }
    });
    return config;
}

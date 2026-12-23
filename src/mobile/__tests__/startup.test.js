import { runInNewContext } from 'node:vm';
import { expect, test, vi } from 'vitest';
import host from '../../../Mobile/SharedClient.cs?raw';

const script = host.match(/var script = \$"(window === top .+?)";/)[1].replace('{channel}', 'sample');

function run(command, url = 'app://0.0.0.1/', frame = false) {
    const startVrcx = vi.fn();
    const window = { startVrcx };
    const page = { window, top: frame ? {} : window, location: new URL(url) };
    const result = runInNewContext(command, page, { contextCodeGeneration: { strings: false, wasm: false } });
    return { result, startVrcx };
}

test('iOS starts the packaged page without MAUI string evaluation', () => {
    // MAUI 10.0.20 silently returns "null" when the page CSP blocks its eval wrapper.
    const wrapped = "try { JSON.stringify(eval(" + JSON.stringify(script) + ")) } catch { 'null' }";
    expect(run(wrapped).result).toBe('null');
    expect(host).toMatch(/#if IOS[^#]*WKWebView web[^#]*await web\.EvaluateJavaScriptAsync\(script\)/);
    for (const url of ['app://0.0.0.1/', 'https://0.0.0.1/']) {
        const { result, startVrcx } = run(script, url);
        expect(result).toBe('started');
        expect(startVrcx).toHaveBeenCalledExactlyOnceWith('sample');
    }
});

test('the startup key stays out of subframes and other pages', () => {
    for (const { result, startVrcx } of [
        run(script, 'app://0.0.0.1/', true),
        run(script, 'app://0.0.0.1/other'),
        run(script, 'https://example.com/'),
        run(script, 'http://0.0.0.1/')
    ]) {
        expect(result).toBe('rejected');
        expect(startVrcx).not.toHaveBeenCalled();
    }
});

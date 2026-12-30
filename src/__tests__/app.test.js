import { initPlugins, initSentry } from '../plugins';
import { useModalStore } from '../stores';
import configRepository from '../services/config';

const mount = vi.hoisted(() => vi.fn());
vi.mock('vue', () => ({
    createApp: () => ({ config: {}, use: vi.fn().mockReturnThis(), mount })
}));
vi.mock('../plugins', () => ({
    initPlugins: vi.fn(),
    initComponents: vi.fn(),
    initRouter: vi.fn(),
    initSentry: vi.fn(),
    i18n: {}
}));
vi.mock('../stores', () => ({ initPiniaPlugins: vi.fn(), pinia: {}, useModalStore: vi.fn() }));
vi.mock('../shared/utils', () => ({ openExternalLink: vi.fn() }));
vi.mock('../queries', () => ({ queryClient: {} }));
vi.mock('../App.vue', () => ({ default: {} }));
vi.mock('@tanstack/vue-query', () => ({ VueQueryPlugin: {} }));

beforeEach(() => {
    vi.resetModules();
    vi.clearAllMocks();
    document.body.innerHTML = '<div id="root"></div>';
});

afterEach(() => {
    delete window.vrcxMobile;
    vi.unstubAllGlobals();
    document.body.replaceChildren();
});

test('a failed config read before Pinia shows database recovery advice without the raw CEF error', async () => {
    const error = new Error(
        'Uncaught System.InvalidOperationException: Could not execute method: Execute(SELECT value FROM configs WHERE key = @key, System.Dynamic.ExpandoObject)\n' +
            'System.Data.SQLite.SQLiteException (0x87AF054E): database disk image is malformed'
    );
    vi.stubGlobal('SQLite', { Execute: vi.fn().mockRejectedValue(error) });
    initPlugins.mockImplementationOnce(() => configRepository.getString('lastUserLoggedIn'));

    await (await import('../app.js')).appReady;

    expect(useModalStore).not.toHaveBeenCalled();
    expect(mount).not.toHaveBeenCalled();
    expect(document.querySelector('h1').textContent).toContain('database is damaged');
    expect(document.querySelector('[role="alert"]').textContent).toContain('Back up your database');
    expect(document.body.textContent).not.toContain('SELECT');
});

test('after mount, SQLite errors still trigger the existing modal and propagate unchanged', async () => {
    const alert = vi.fn();
    const error = new Error('database is locked');
    vi.stubGlobal('$pinia', {});
    vi.stubGlobal('SQLite', { Execute: vi.fn().mockRejectedValue(error) });
    useModalStore.mockReturnValueOnce({ alert });

    await expect(configRepository.getString('lastUserLoggedIn')).rejects.toBe(error);
    expect(alert).toHaveBeenCalledOnce();
});

test('a late plugin rejection gives a safe retry without rerunning setup in place', async () => {
    const reload = vi.fn();
    vi.stubGlobal('location', { reload });
    initSentry.mockRejectedValueOnce(new Error('private value'));
    await (await import('../app.js')).appReady;

    expect(mount).not.toHaveBeenCalled();
    expect(document.body.textContent).toContain('VRCX could not start');
    expect(document.body.textContent).not.toContain('private value');
    expect(reload).not.toHaveBeenCalled();
    document.querySelector('button').click();
    expect(reload).toHaveBeenCalledOnce();
    expect(initPlugins).toHaveBeenCalledOnce();
});

test('a synchronous mount failure replaces the partial interface', async () => {
    mount.mockImplementationOnce(() => {
        document.getElementById('root').textContent = 'partial';
        throw new Error('render failed');
    });
    await (await import('../app.js')).appReady;
    expect(document.body.textContent).not.toContain('partial');
    expect(document.querySelector('button').textContent).toBe('Retry startup');
});

test('normal startup mounts once without a recovery screen', async () => {
    await (await import('../app.js')).appReady;
    expect(mount).toHaveBeenCalledWith('#root');
    expect(mount).toHaveBeenCalledOnce();
    expect(document.querySelector('[role="alert"]')).toBeNull();
});

test('the mobile host receives startup failures for its own recovery screen', async () => {
    window.vrcxMobile = {};
    initPlugins.mockRejectedValueOnce(new Error('bridge unavailable'));
    await expect((await import('../app.js')).appReady).rejects.toThrow('bridge unavailable');
    expect(document.querySelector('button')).toBeNull();
});

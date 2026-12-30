using System.Security.Cryptography;
using VRCX.Server.VRChat;

namespace VRCX.Server;

// Only the tracker runs this state machine. HTTP workers signal a possible
// expiry, but never sign in or replay a client operation themselves.
internal sealed class SessionRecovery(State state, SessionStore store)
{
    private static SavedSession Pause(SavedSession saved, LoginState reason) =>
        new(saved.Auth, Phase: reason, LoginId: saved.LoginId);

    internal async Task<SavedSession?> Check(Api api, SavedSession saved, bool restore, CancellationToken ct)
    {
        try
        {
            if (restore)
            {
                if (saved.Trusted != null) api.UseTrustedCookie(saved.Trusted);
                await api.Restore(saved.Auth, ct);
            }
            else if (api.Session.Length > 0) await api.RefreshMe(ct);
        }
        catch (ApiError ex) when (ex.Status == 401)
        {
            Reject(api, saved, ex.NeedsCode);
            return null;
        }
        if (api.Session.Length == 0)
        {
            Reject(api, saved, false);
            return null;
        }
        if (api.UserId != state.Account)
        {
            store.Replace(saved, Pause(saved, LoginState.WrongAccount));
            return null;
        }
        return SaveCookies(api, saved);
    }

    private void Reject(Api api, SavedSession saved, bool needsCode)
    {
        // A missing or explicitly cleared remembered-device cookie must not
        // turn into an endless series of email verification requests.
        var trusted = api.TrustedCookie;
        SavedSession next;
        if (saved.Remembered == null) next = Pause(saved, LoginState.Expired);
        else if (needsCode || (saved.Trusted != null && trusted == null))
            next = Pause(saved, LoginState.Verification);
        else next = saved with { Phase = LoginState.Renew, Trusted = trusted };
        store.Replace(saved, next);
    }

    internal SavedSession? SaveCookies(Api api, SavedSession saved)
    {
        if (api.AuthCookie is not { } auth) return saved;
        var trusted = saved.Remembered == null ? null : api.TrustedCookie;
        // If trust expired while auth is still good, keep tracking until the
        // next login is actually needed. Never submit that expired cookie.
        if (trusted == null && saved.Trusted != null)
            trusted = new SavedCookie("", DateTimeOffset.UnixEpoch);
        var updated = saved with { Auth = auth, Trusted = trusted };
        if (updated == saved) return saved;
        return store.Replace(saved, updated) ? updated : null;
    }

    internal async Task Renew(Api api, SavedSession saved, CancellationToken ct)
    {
        if (saved.Phase != LoginState.Renew || saved.Remembered == null ||
            saved.RetryAt > DateTimeOffset.UtcNow) return;
        if (saved.Trusted is { Expired: true })
        {
            store.Replace(saved, Pause(saved, LoginState.Verification));
            return;
        }
        // Persist the cooldown before contacting VRChat. It survives timeouts,
        // immediate revocation of a new session, and container restarts.
        var attempt = saved with { RetryAt = DateTimeOffset.UtcNow.AddMinutes(5) };
        if (!store.Replace(saved, attempt)) return;
        try
        {
            var login = store.Unprotect(saved.Remembered);
            if (saved.Trusted != null) api.UseTrustedCookie(saved.Trusted);
            ct.ThrowIfCancellationRequested();
            await api.LoginWithPassword(login.Username, login.Password, _ =>
                throw new ApiError(401, "Interactive verification required.", needsCode: true), ct);
            if (api.UserId != state.Account || api.AuthCookie is not { } auth)
            {
                store.Replace(attempt, Pause(saved, LoginState.WrongAccount));
                await Tracker.Revoke(api, ct);
                return;
            }
            var active = attempt with { Phase = LoginState.Active, Auth = auth, Trusted = api.TrustedCookie };
            if (!store.Replace(attempt, active)) await Tracker.Revoke(api, ct);
        }
        catch (ApiError ex) when (ex.Status == 429)
        {
            if (api.RetryAfter > attempt.RetryAt)
                store.Replace(attempt, attempt with { RetryAt = api.RetryAfter });
        }
        catch (ApiError ex) when (ex.Status is >= 400 and < 500)
        {
            store.Replace(attempt, Pause(saved, ex.NeedsCode ? LoginState.Verification : LoginState.Credentials));
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidDataException)
        {
            store.Replace(attempt, Pause(saved, LoginState.Credentials));
        }
    }
}

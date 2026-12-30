using System.Net;
using System.Text;
using VRCX.Server;
using VRCX.Server.VRChat;

internal static class TestRenewal
{
    private const string Profile = """{"id":"usr_local"}""";
    private static readonly Credentials Login = new("localuser", "localpassword");

    private sealed class TrackerTransport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            send(request, ct);
    }

    internal static async Task RunTracker(State state)
    {
        var store = new SessionStore(state);
        var first = new SavedSession(new("old-session"), new("trusted-cookie"), store.Protect(Login));
        if (!store.Replace(null, first)) throw new Exception("Test volume is already signed in");
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signIns = 0;
        var checks = 0;
        var profile = System.Text.Json.JsonSerializer.Serialize(new { id = state.Account });
        async Task<HttpResponseMessage> Handle(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            var cookie = request.Headers.GetValues("Cookie").Single();
            if (request.Headers.Authorization != null)
            {
                if (path != "/api/1/auth/user" || cookie != "twoFactorAuth=trusted-cookie")
                    throw new Exception("Unexpected sign-in");
                Interlocked.Increment(ref signIns);
                return Reply(200, profile, "auth=renewed-session");
            }
            if (path == "/api/1/auth/user")
            {
                var initial = Interlocked.Increment(ref checks) == 1;
                return initial || cookie == "auth=renewed-session" ? Reply(200, profile) : Reply(401);
            }
            if (path == "/api/1/auth/user/friends")
            {
                if (cookie == "auth=old-session") return Reply(401);
                if (cookie == "auth=renewed-session") resumed.TrySetResult();
            }
            // Hold the pipeline token request open, so no WebSocket is created.
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException();
        }
        var tracker = new Tracker(state) { CreateApi = () => new Api(new TrackerTransport(Handle), new CookieContainer()) };
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = tracker.Run(stop.Token);
        try
        {
            await resumed.Task.WaitAsync(stop.Token);
            if (signIns != 1 || checks != 3 || store.Read()?.Auth.Value != "renewed-session" ||
                tracker.RenewalStatus != "enabled")
                throw new Exception("Tracker failed to recover from a background 401");
        }
        finally
        {
            stop.Cancel();
            await run;
            store.Remove();
        }
        Console.WriteLine("Passed automatic tracker recovery while the pipeline is quiet");
    }

    private static HttpResponseMessage Reply(int status, string body = "{}", params string[] cookies)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        foreach (var cookie in cookies)
            response.Headers.TryAddWithoutValidation("Set-Cookie", cookie + "; Path=/; Secure; HttpOnly");
        return response;
    }

    private sealed class Endpoint(Func<bool, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        internal int Calls, Revocations;
        internal Api Open() => new(this, new CookieContainer());

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var cookie = request.Headers.TryGetValues("Cookie", out var headers) ? headers.Single() : "";
            var basic = request.Headers.Authorization;
            if (request.RequestUri == new Uri(Api.Root, "logout") && request.Method == HttpMethod.Put &&
                basic == null && cookie == "auth=replacement")
            {
                Revocations++;
                return Task.FromResult(Reply(200));
            }
            if (request.RequestUri != new Uri(Api.Root, "auth/user") || request.Method != HttpMethod.Get ||
                basic != null && basic.ToString() != "Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("localuser:localpassword")))
                throw new Exception("Unexpected sign-in request");
            Calls++;
            return Task.FromResult(respond(basic != null, cookie));
        }
    }

    internal static async Task Run()
    {
        var late = new TaskCompletionSource<HttpResponseMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var concurrent = new Api(new TrackerTransport((request, _) => request.RequestUri!.AbsolutePath switch
        {
            "/api/1/auth/user" => Task.FromResult(Reply(200, Profile)),
            "/api/1/config" => Task.FromResult(Reply(200, "{}", "auth=newer", "twoFactorAuth=newtrust")),
            _ => late.Task
        }), new CookieContainer()))
        {
            await concurrent.Restore("older", default);
            var slow = concurrent.Send("users/usr_local");
            await concurrent.Send("config");
            late.SetResult(Reply(401, "{}", "auth=; Max-Age=0", "twoFactorAuth=; Max-Age=0"));
            try { await slow; }
            catch (ApiError ex) when (ex.Status == 401) { }
            if (concurrent.Session != "newer" || concurrent.TrustedCookie?.Value != "newtrust" ||
                !concurrent.TakeSessionCheck())
                throw new Exception("Stale response undid a concurrent rotation");
        }
        var dir = Directory.CreateTempSubdirectory("VRCX-renew-");
        try
        {
            var state = new State(dir.FullName, "usr_local", IPAddress.Loopback);
            var store = new SessionStore(state);
            var recovery = new SessionRecovery(state, store);
            SavedSession Read() => store.Read() ?? throw new Exception("Missing login state");
            state.Save("tracking.session", "legacy");
            // login --remember starts before the worker finishes restoring the old
            // cookie. The worker marks it expired while the user is entering 2FA.
            var beforePrompt = Read();
            using (var legacy = new Endpoint((_, _) => Reply(401)).Open())
            {
                if (Read().Auth.Value != "legacy" || await recovery.Check(legacy, Read(), true, default) != null ||
                    Read().Phase != LoginState.Expired || Read().Remembered != null)
                    throw new Exception("Legacy login unexpectedly enabled credential recovery");
            }

            var signup = new Endpoint((basic, cookie) => basic && cookie == ""
                ? Reply(200, Profile, "auth=first", "twoFactorAuth=trusted")
                : throw new Exception("Unexpected interactive login"));
            using (var api = signup.Open())
            {
                await api.LoginWithPassword(Login.Username, Login.Password, _ => throw new Exception(), default);
                await Tracker.SaveLogin(state, api, default, Login, beforePrompt);
            }
            var payload = state.Read("tracking.session")!;
            if (payload.Contains(Login.Username) || payload.Contains(Login.Password) || Read().Remembered == null ||
                Read().Trusted?.Value != "trusted" || Read().DeviceStatus != "saved" || Read().LoginId == Guid.Empty)
                throw new Exception("Unexpected remembered login storage");

            var original = Read();
            if (store.CompleteLogin(beforePrompt, original) || Read() != original)
                throw new Exception("Second prompt replaced an already completed sign-in");
            using (var outage = new Endpoint((_, _) => Reply(503)).Open())
            {
                try { await recovery.Check(outage, original, true, default); }
                catch (ApiError ex) when (ex.Status == 503) { }
                if (Read() != original) throw new Exception("Temporary outage changed the saved session");
            }
            using (var cleared = new Endpoint((_, _) => Reply(401, "{}", "twoFactorAuth=; Max-Age=0")).Open())
            {
                if (await recovery.Check(cleared, original, true, default) != null ||
                    Read().Phase != LoginState.Verification || !store.Replace(Read(), original))
                    throw new Exception("Cleared device trust allowed automatic sign-in");
            }

            var session = new Endpoint((basic, cookie) => (basic, cookie) switch
            {
                (false, "auth=first") => Reply(200, Profile, "auth=rotated", "twoFactorAuth=updated"),
                (false, "auth=rotated") => Reply(401),
                _ => throw new Exception("A session check submitted credentials")
            });
            using (var api = session.Open())
            {
                if (await recovery.Check(api, Read(), true, default) != Read() ||
                    Read().Auth.Value != "rotated" || Read().Trusted?.Value != "updated")
                    throw new Exception("Session rotation was lost");
                if (await recovery.Check(api, Read(), false, default) != null || Read().Phase != LoginState.Renew)
                    throw new Exception("A confirmed 401 did not schedule recovery");
            }
            var rejected = Read();

            async Task<Endpoint> Renew(Func<HttpResponseMessage> response)
            {
                if (!store.Replace(store.Read(), rejected)) throw new Exception("Failed to prepare test login");
                var server = new Endpoint((basic, cookie) => basic && cookie == "twoFactorAuth=updated"
                    ? response() : throw new Exception("Renewal did not isolate device trust"));
                using var fresh = server.Open();
                await recovery.Renew(fresh, rejected, default);
                // A late worker with the old snapshot must not submit credentials again.
                await recovery.Renew(fresh, rejected, default);
                if (server.Calls != 1) throw new Exception("Repeated sign-in with stale state");
                return server;
            }

            await Renew(() => Reply(200, Profile, "auth=replacement", "twoFactorAuth=next"));
            var restarted = new SessionStore(state);
            using (var api = new Endpoint((basic, cookie) => !basic && cookie == "auth=replacement"
                ? Reply(200, Profile) : throw new Exception("Restart failed to reuse the replacement")).Open())
            {
                if (restarted.Read() is not { Phase: LoginState.Active, Trusted.Value: "next" } saved ||
                    await new SessionRecovery(state, restarted).Check(api, saved, true, default) == null)
                    throw new Exception("Renewal did not survive restart");
            }

            await Renew(() => Reply(200, """{"requiresTwoFactorAuth":["totp"]}""", "auth=pending"));
            if (Read().Phase != LoginState.Verification || Read().Auth.Value == "pending")
                throw new Exception("Fresh 2FA did not stop automatic sign-in");
            await Renew(() => Reply(401));
            if (Read().Phase != LoginState.Credentials) throw new Exception("Bad password did not pause recovery");
            var wrong = await Renew(() => Reply(200, """{"id":"usr_other"}""", "auth=replacement"));
            if (Read().Phase != LoginState.WrongAccount || wrong.Revocations != 1)
                throw new Exception("Unexpected account accepted");

            var limited = await Renew(() =>
            {
                var response = Reply(429);
                response.Headers.RetryAfter = new(TimeSpan.FromMinutes(15));
                return response;
            });
            if (Read().Phase != LoginState.Renew || Read().RetryAt < DateTimeOffset.UtcNow.AddMinutes(14))
                throw new Exception("Rate limit was lost");
            using (var api = limited.Open()) await recovery.Renew(api, Read(), default);
            if (limited.Calls != 1) throw new Exception("Retried sign-in during cooldown");

            var race = await Renew(() =>
            {
                restarted.Remove();
                return Reply(200, Profile, "auth=replacement");
            });
            if (store.Read() != null || race.Revocations != 1) throw new Exception("Renewal undid a logout");
            Console.WriteLine("Passed opt-in session renewal, restart, 2FA, wrong account, rate limits and logout race");

            var ordinary = new SavedSession(new("ordinary"));
            if (!store.CompleteLogin(null, ordinary)) throw new Exception("Missing ordinary login");
            var upgrading = Read();
            var rotated = upgrading with { Auth = new("rotated") };
            if (upgrading.DeviceStatus != "not saved" || !store.Replace(upgrading, rotated) ||
                !store.CompleteLogin(upgrading, original) || Read().Auth != original.Auth)
                throw new Exception("Rotation interrupted an interactive login upgrade");
            if ((original with { Trusted = new("stale", DateTimeOffset.UnixEpoch) }).DeviceStatus != "expired")
                throw new Exception("Expired trust reported as usable");
            store.Remove();
            if (store.CompleteLogin(upgrading, original) || store.Read() != null)
                throw new Exception("Prompt undid a logout");
            if (!store.CompleteLogin(null, ordinary) || store.CompleteLogin(upgrading, original) ||
                Read().LoginId == upgrading.LoginId || Read().Auth != ordinary.Auth)
                throw new Exception("Stale prompt replaced another login");
            Console.WriteLine("Passed login during startup expiry, cookie rotation, competing prompts and logout");
        }
        finally { dir.Delete(true); }
    }
}

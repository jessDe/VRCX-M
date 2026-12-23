using VRCX.Mobile.VRChat;
using System.Text.Json.Nodes;

namespace VRCX.Mobile;

internal static class GameLauncher
{
    internal static async Task Show(Page page, Api api, string location, string shortName, CancellationToken ct)
    {
        var target = location.Length == 0 ? null : GameTarget.Parse(location, shortName);
        if (target != null)
        {
            const string invite = "Send myself an invite and open VRChat";
            const string website = "Open VRChat launch page";
            const string direct = "Open in VRChat";
#if IOS
            // Only offer the actions that keep instance secrets on verified links.
            var choices = target.Instance.Length == 0 ? new[] { direct, website } : [invite, website];
#else
            var choices = target.Instance.Length == 0 ? new[] { direct, website } : [direct, invite, website];
#endif
            var action = await page.DisplayActionSheetAsync("Launch VRChat", "Cancel", null, choices);
            ct.ThrowIfCancellationRequested();
            if (action == website)
            {
                await Browser.Default.OpenAsync(target.WebLink, BrowserLaunchMode.External);
                return;
            }
            if (action == invite)
            {
                var payload = new JsonObject();
                if (target.ShortName.Length > 0) payload["shortName"] = target.ShortName;
                await api.Send("invite/myself/to/" + target.Location, "POST", payload, ct);
                ct.ThrowIfCancellationRequested();
                target = null;
            }
            else if (action != direct) return;
        }

        if (await TryOpen(target)) return;
        if (target != null)
        {
            await Browser.Default.OpenAsync(target.WebLink, BrowserLaunchMode.External);
            return;
        }
        if (await page.DisplayAlertAsync("Open VRChat", "Your device didn’t open VRChat directly. Open it manually or use its store page.", "Store page", "Close"))
            await Launcher.Default.OpenAsync(StoreLink);
    }

#if ANDROID
    private const string StoreLink = "https://play.google.com/store/apps/details?id=com.vrchat.mobile.playstore";
    private static Task<bool> TryOpen(GameTarget? target)
    {
        var activity = Platform.CurrentActivity;
        if (activity == null) return Task.FromResult(false);
        foreach (var package in new[] { "com.vrchat.mobile.playstore", "com.vrchat.mobile" })
        {
            if (target == null)
            {
                using var start = activity.PackageManager?.GetLaunchIntentForPackage(package);
                if (start == null) continue;
                try { activity.StartActivity(start); return Task.FromResult(true); }
                catch (Android.Content.ActivityNotFoundException) { continue; }
            }
            foreach (var link in new[] { target.WebLink, target.AppLink })
            {
                using var intent = new Android.Content.Intent(Android.Content.Intent.ActionView, Android.Net.Uri.Parse(link));
                intent.SetPackage(package);
                intent.AddCategory(Android.Content.Intent.CategoryBrowsable);
                try { activity.StartActivity(intent); return Task.FromResult(true); }
                catch (Android.Content.ActivityNotFoundException) { }
            }
        }
        return Task.FromResult(false);
    }
#elif IOS
    private const string StoreLink = "https://apps.apple.com/app/id6448578770";
    private static async Task<bool> TryOpen(GameTarget? target)
    {
        // A custom URL scheme has no verified owner on iOS. Use the official
        // HTTPS page for instances so private nonces never go to an arbitrary app.
        if (target != null && target.Instance.Length > 0) return false;
        return await Launcher.Default.TryOpenAsync(target?.AppLink ?? "vrchat://");
    }
#endif
}

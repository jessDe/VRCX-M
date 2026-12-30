# VRCX Mobile

VRCX Mobile runs the VRCX Vue client in a .NET 10 MAUI host on Android and iOS. The packaged app uses the same `src/app.js`, Pinia stores, router, views, dialogs, styles, translations and database schema as the desktop source in this branch. `src/mobile/` provides touch navigation and the mobile bridge. It runs independently of your PC. Pair with the **PC** branch for optional library sync.

## Sign in

Version 1.4 supports a Docker session as well as standalone operation. With Docker, sign in to VRChat once on the Docker host. The server handles API requests, profile images and live events. The phone keeps the pairing encrypted and never needs the server’s VRChat cookie. A paired phone waits for Docker if the server is offline. The saved library remains available.

For a dense or wrapped terminal QR, use **Show server QR** on a paired PC. The scan screen also offers **Open QR image** and **Paste code**. Use only a trusted VRCX pairing code. Keep any saved image private and remove it when finished. A VRChat login QR authorizes a device and cannot pair a sync server.

**Away from home** — Version 1.3 supports a Docker server behind Cloudflare Tunnel. Follow the [Server setup](https://github.com/jessDe/VRCX-M/blob/Server/SERVER.md#cloudflare-tunnel), then scan its new QR. Confirm that the hostname matches your domain. The phone connects over WSS on port 443 and checks the paired server certificate inside that connection. No Cloudflare app is needed. A LAN QR keeps using the local network.

**From Docker** — Update the **Server** branch on the host. Enable tracking and sign in using `docker compose exec server dotnet VRCX.Server.dll login` if needed. Choose **Scan PC or server QR** and scan the output of `docker compose exec server dotnet VRCX.Server.dll pair` or the PC client's **Show server QR**. Confirm the host and account. If already signed in, scan inside the **PC** library. Treat the pairing QR as an account credential. A paired client can perform actions as your signed-in account. Keep the code private.

Version 1.4.1 reconnects automatically with your saved Docker pairing after a failed startup or an interrupted login. Keep VRCX open or return to it after the server is back. Retries start at 2 seconds and increase to 30 seconds. **Retry now** skips the wait. You can browse **Open PC library** while offline and return to resume retries. If Docker's VRChat session expires, renew it on the host. The phone reconnects on its own. Check whether any interrupted action succeeded before repeating it.

**More → Sign out** pauses automatic access on this phone and keeps the library. If version 1.4.0 already paused your connection, tap **Connect to saved Docker server** once. If the saved code only allows sync or the server credentials were rotated, scan a fresh Docker QR for the same account on the welcome screen. Your existing history and pending edits stay on the phone. To return to standalone mode, sync any pending edits before forgetting the pairing in the library. Forgetting erases the cached library and unsent edits.

**From your PC** — Sign in with the updated PC build. In **Settings → Integrations → Mobile sync** start sync and leave that page open. On the phone tap **Scan PC or server QR**, allow camera access and scan your own PC. Confirm the PC and data sharing. Check the code on both screens and select **Approve matching code** on PC within two minutes. VRChat issues the phone a separate session. The QR contains a private pairing secret, never a password or login cookie. A code scan alone cannot sign someone in.

**Without a PC**

Choose **Sign in with VRChat** and then **Open vrchat.com**. In the browser, sign into VRChat, complete any verification and approve only if the device code matches. Return to VRCX. If the browser does not open, enter the displayed code at [VRChat device approval](https://vrchat.com/home/device). Never share a sign-in code.

The [device flow](https://next.vrchat.community/reference/create-device-code) keeps your password in VRChat's browser flow. VRCX stores a session cookie using platform secure storage. The native host handles authenticated requests and the foreground WebSocket. **More → Sign out** removes the saved session and requests server logout. Local history, settings and the PC library remain on the device.

## On your phone

In Docker mode, open **More → Settings → Media → Local image cache** to see how much of the phone's image cache is in use and change its limit. In the native interface, choose **Me → Image cache**. Both interfaces share one limit, which defaults to **128 MiB**. Enter a whole number from 0 to 10,240 MiB. Setting 0 pauses disk caching and keeps existing images.

Lowering the limit keeps existing images until a new image needs space. The phone then removes the least recently used images first. Each version, size and query string has its own entry. Usage counts at least 4 KiB per image and excludes database overhead. Android or iOS may clear the cache and its saved limit under storage pressure.

The image cache is separate from the encrypted library. It stores image bytes and hashed lookup keys in the app's cache directory. Each pairing can only reuse its own images. Missing images still go through Docker.

In Docker mode the server records the Feed and friendship transitions, including during reconnects. The phone can show live notifications and refreshes saved events on sync. It does not start a second recorder during an outage. Direct PC and standalone modes keep local recording. Phone game logs still come from the selected local file or folder.

**Friends** shows your friends and groups. Tap your profile picture in the header to open your profile, or **PC** for the synced library. **Feed**, **Search** and **Notification** are always in the bottom bar. On phones, activity rows put the name and date above the details. Tap the chevron to expand a Feed entry.

**More** includes favorites, settings, game logs, avatars, charts and dashboards. The back arrow returns to the same place in **More**. Use **Groups** in Favorites to pick a collection. In **Friend List**, tap the three dots for loading options or **Table View** to browse the full desktop columns. In **Game Log**, tap the folder icon to import a log or watch a folder.

Choose **More → New Dashboard** to build a dashboard. Tap the pencil in its header to edit it again. Under **More → Settings → Interface**, select the PC theme, font and language.

The PC button opens the encrypted library and pairing controls. With a matching pairing, the shared profile, world and avatar memo editors read and queue edits in that library. Without one, they use the phone's per-account SQLite database. During a merge, existing local memos enter the same queue. If both copies differ, use **Pending** to choose which text to keep.

Features that require a running PC game, SteamVR, desktop files, external API hosts or file uploads are unavailable. Some PC controls inside shared dialogs may still appear. Live events require the app in the foreground. Use a current Android System WebView or iOS 16.4 or newer for the shared UI.

### Launch VRChat

Use **More → Launch VRChat**, the launch action in a world's menu or an instance's launch button. Android tries the installed VRChat app. iOS tries the VRChat URL scheme for the app and worlds. If the phone cannot handle a world link, VRCX opens VRChat's launch page. Direct joining depends on the VRChat app and your access to the instance.

For an instance, you can choose **Send myself an invite and open VRChat** and accept the invitation in the game. VRCX only sends an invite when you select this option. On iOS, use this option or the official launch page. VRCX keeps private instance links out of unverified iOS URL schemes.

### Game Log

First enable full logging in VRChat under **Quick Menu → Settings → Debug**. See [VRChat's mobile output log instructions](https://help.vrchat.com/hc/en-us/articles/19651108531859-VRChat-Mobile-How-do-I-access-my-Output-Logs).

- **iOS** — Look under **Files → On My iPhone → VRChat**. Select the folder containing the logs if Files allows it, or pick an individual log.
- **Android** — Use **Main Menu → Settings → Debug → Share Log File** and save a copy in a dedicated folder such as Downloads/VRChat. Export again after playing. VRCX can only see the copies you share.

In **More → Game Log**, tap the folder icon, then choose **Import log** for one .txt or .log file (extract archives first) or **Watch folder** for recurring checks. Watching checks the newest eight matching files directly in the folder every 30 seconds in the foreground and on return. It looks for output_log* and VRChat* text or log files and Player.log. The limit per file is 64 MB and 50,000 events. Watching ends when you stop it, switch to native mode, sign out or restart the app.

The importer reads VRChat room visits, player arrivals and departures using the phone's local time zone. Durations depend on the closing events in the log. Repeated imports skip duplicates. Imported history merges with the paired PC. Stopping a watch leaves imported history intact.

### Native mode

Choose **More → Native mode** to open the original phone screens, including calendar and group browsing. Use **Me → Use PC interface** to return. If startup takes more than ten seconds, you can wait, retry the PC interface or choose native mode. The app keeps loading until you choose an action.

| Screen | Features |
| --- | --- |
| Friends | Online and offline pages, foreground activity feed, notes and moderation. Open a profile to manage friendship, send an invitation or request, see mutuals, mute or block. |
| Explore | Search users, worlds and groups. Browse trending worlds, new releases and calendar events. Paste a user, world, avatar or group ID in the search bar and press Search. |
| Saved | VRChat favorites, memberships, group instances, followed events and your own avatars and worlds. Open a record for favorite groups, avatar selection, group posts, event follows or instance creation. |
| Inbox | Friend requests, invitations, sent notifications, group updates and available responses. |
| Me | View your profile, change status, save up to 12 status presets per account, edit your bio, open the VRChat status page or sign out. |
| PC | Pair, sync and browse the encrypted offline library. **PC •** means edits remain queued. **PC !** means automatic sync failed. Open the library for details. |

Swipe the category strip for more lists. **Filter loaded records** searches the current pages locally. **Load more** requests another page. VRChat controls which information and actions are available to each user. Some favorite friends may appear as IDs until their names have been loaded.

The native live feed keeps up to 200 events in memory. There are no background push alerts.

## Build the shared UI first

Use Node.js 24.15 and run the following in the repository root before building with Rider or dotnet. Repeat the second command after changing Vue sources. Vite writes only to the ignored `Mobile/wwwroot` directory. The iPhone packaging script runs the second command itself.

```sh
npm ci --ignore-scripts
npm run build:mobile
```

## Build Android

Install the .NET 10 SDK, MAUI Android workload, Android SDK with platform 36, and JDK 21. Run from this directory so the SDK selector in global.json applies.

```sh
dotnet workload install maui-android
dotnet build VRCX.Mobile.csproj -f net10.0-android -c Debug -p:TargetFrameworks=net10.0-android
```

Install the **-Signed.apk** in `bin/Debug/net10.0-android/` on a test device. This is a debug build with the assemblies embedded. For distribution, set your own application ID and configure release signing with your own keystore outside Git.

## Build iOS

### Unsigned IPA for sideloading

On a Mac with Xcode 26.5 selected, install .NET SDK 10.0.109 and run these commands from the repository root.

```sh
npm ci --ignore-scripts
cd Mobile
dotnet workload install maui-ios --version 10.0.109.1
bash build-ipa.sh
```

The script checks the app bundle, device platform and ARM64 executable before copying the archive to `Mobile/bin/sideload/VRCX-Mobile.ipa`. It also writes a SHA-256 checksum. Import the IPA into a sideloading tool that signs the app for your device. The archive has no Apple provisioning profile or distribution signature.

The **VRCX Mobile iPhone IPA** workflow runs on a GitHub-hosted Mac when its workflow file or the packaging script changes on the `Mobile` branch. Enable Actions on your fork before pushing. Download the **VRCX-Mobile-unsigned** artifact from the successful run and unzip the outer artifact once. Keep the IPA itself intact.

### Simulator and signed archives

Use a Mac with a compatible Xcode installation and .NET 10 SDK. On Apple silicon, build the iOS simulator app with

```sh
dotnet workload install maui-ios
dotnet build VRCX.Mobile.csproj -f net10.0-ios -c Debug -p:TargetFrameworks=net10.0-ios -p:RuntimeIdentifier=iossimulator-arm64
```

For an iPhone, set a unique ApplicationId in the project and configure your Apple signing identity and provisioning profile on the Mac. With signing configured, archive with

```sh
dotnet publish VRCX.Mobile.csproj -f net10.0-ios -c Release -p:TargetFrameworks=net10.0-ios -p:RuntimeIdentifier=ios-arm64 -p:ArchiveOnBuild=true
```

Allow local network access when prompted. A Windows-only iOS compilation checks managed code but cannot produce the signed app.

## Optional PC sync

Open **PC** while signed in, or **Open PC library** from the welcome screen without signing in. The signed-in app checks the VRChat user ID before using the paired library. The signed-out library remains accessible to anyone who can unlock this device.

1. On a trusted Wi-Fi network, open the PC branch of VRCX and sign in. In **Settings → Integrations → Mobile sync**, choose the PC's private IPv4 address and click **Start sync**. Permit TCP 47853 on that private network if necessary.
2. Tap **Scan PC or server QR** to pair. For a replacement, open the PC library's **PC** button first. Pasting remains available. Keep the code secret. Anyone with the code on this network can read and add records while sync is running.
3. Browse and search people, favorite groups, worlds, avatars, local memos and the most recent 200 visits and friend events. Scroll the filter bar sideways to see every category. Cached VRChat notes and activity are read-only. Local favorites, visits and memos are shared across accounts in the same PC database.
4. Tap a record in the library or **PC memo** on a live person, world or avatar. Clear the text to delete it. Saving queues the edit. The library syncs on opening and every two minutes while visible. Automatic sync also runs on the signed-in main screen for the matching account. Tap **Sync** for an immediate exchange. The queue holds 50 edits of up to 4,096 characters each. Use **Pending** to resolve changes made on both devices.
5. Stopping sync, signing out or restarting the desktop revokes the code. Scan the new code from the library's **PC** button. Pending edits for the same account are preserved. Ending sync does not revoke the phone's separate VRChat session.

### What merges

When signed in on both updated builds, VRCX merges the seven Game Log tables, five feed histories, friendship history, both notification histories, avatar history, local favorite groups and prints, avatar tags and cached world and avatar details. The Game Log includes private instance identifiers. Local PC favorites, caches, tags, logs and memos can span multiple accounts sharing one PC database. Keep a backup before pairing. The library's Activity tab is a 200-event preview. The merged tables have no 200-row limit.

After the first database sync, matching Feed observations from the same user within two seconds are treated as one event. An intervening state change starts a new event. Existing history is left intact. Update all connected clients and the server to apply the rule on each device.

The merge adds missing records in batches, keeps existing records with matching keys and fills missing session durations. It does not mirror deletions outside the paired memo editor. Items present on one device can reappear on the other. Settings, passwords, cookies, raw files, derived charts and live VRChat account state are excluded. VRChat itself maintains the live account. The signed-out library and older PC codes support the original library and memo sync only.

The mobile library and pairing code are encrypted together with a device-protected key. Forgetting the PC removes the pairing, offline library and unsent memo queue. Merged SQLite records remain on both devices. Forget the library before switching the paired account. **Edit VRChat note** updates the online account. VRChat favorites and local PC favorites are separate.

## Offline checks

Run `dotnet run --project tests/MobileApi` from the repository root. This tests login, session restore and expiry, requests, data mapping, feed parsing, rate limiting, account checks and the encrypted library with an offline HTTP fixture and temporary storage. The production app does not include that fixture. The PC branch has a separate loopback integration test under `tests/MobileSync`.

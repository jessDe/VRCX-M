# VRCX Mobile

VRCX Mobile runs the VRCX Vue client in a .NET 10 MAUI host on Android and iOS. The packaged app uses the same `src/app.js`, Pinia stores, router, views, dialogs, styles, translations and database schema as the desktop source in this branch. `src/mobile/` provides touch navigation and the mobile bridge. It runs independently of your PC. Pair with the **PC** branch for optional library sync.

## Sign in

Choose **Sign in with VRChat** and then **Open vrchat.com**. In the browser, sign into VRChat, complete any verification and approve only if the device code matches. Return to VRCX. If the browser does not open, enter the displayed code at [VRChat device approval](https://vrchat.com/home/device). Never share a sign-in code.

The [device flow](https://next.vrchat.community/reference/create-device-code) keeps your password in VRChat's browser flow. VRCX stores a session cookie using platform secure storage. The native host handles authenticated requests and the foreground WebSocket. **More → Sign out** removes the saved session and requests server logout. Local history, settings and the PC library remain on the device.

## On your phone

**Friends** shows the PC friends sidebar. Use **Feed**, **Search**, and **Notification** for the corresponding PC views. **More** opens the other available views, including friend locations, instances, favorites, friend list and history, moderation, avatars, charts and settings. Tap your display name for your profile. Swipe wide tables and tab strips horizontally.

Choose **More → New Dashboard** to build a dashboard. Tap the pencil in its header to edit it again. Under **More → Settings → Interface**, select the PC theme, font and language.

The PC button opens the encrypted library and pairing controls. With a matching pairing, the shared profile, world and avatar memo editors read and queue edits in that library. Without one, they use the phone's per-account SQLite database. Local history and settings stay in this app-private SQLite database. Pairing does not upload existing phone-only history or memos. Forgetting the PC library leaves the separate phone database intact.

Features that require a running PC game, SteamVR, desktop files, external API hosts or file uploads are unavailable. Some PC controls inside shared dialogs may still appear. Live events require the app in the foreground. Use a current Android System WebView or iOS 16.4 or newer for the shared UI.

### Launch VRChat

Use **More → Launch VRChat**, the launch action in a world's menu or an instance's launch button. Android tries the installed VRChat app. iOS tries the VRChat URL scheme for the app and worlds. If the phone cannot handle a world link, VRCX opens VRChat's launch page. Direct joining depends on the VRChat app and your access to the instance.

For an instance, you can choose **Send myself an invite and open VRChat** and accept the invitation in the game. VRCX only sends an invite when you select this option. On iOS, use this option or the official launch page. VRCX keeps private instance links out of unverified iOS URL schemes.

### Game Log

First enable full logging in VRChat under **Quick Menu → Settings → Debug**. See [VRChat's mobile output log instructions](https://help.vrchat.com/hc/en-us/articles/19651108531859-VRChat-Mobile-How-do-I-access-my-Output-Logs).

- **iOS** — Look under **Files → On My iPhone → VRChat**. Select the folder containing the logs if Files allows it, or pick an individual log.
- **Android** — Use **Main Menu → Settings → Debug → Share Log File** and save a copy in a dedicated folder such as Downloads/VRChat. Export again after playing. VRCX can only see the copies you share.

In **More → Game Log**, use **Import log** for one .txt or .log file (extract archives first) or **Watch folder** for recurring checks. Watching checks the newest eight matching files directly in the folder every 30 seconds in the foreground and on return. It looks for output_log* and VRChat* text or log files and Player.log. The limit per file is 64 MB and 50,000 events. Watching ends when you stop it, switch to native mode, sign out or restart the app.

The importer reads VRChat room visits, player arrivals and departures using the phone's local time zone. Durations depend on the closing events in the log. Repeated imports skip duplicates. History stays in the current account's local Game Log, separate from PC library sync. Stopping a watch leaves imported history intact.

### Native mode

Choose **More → Native mode** to open the original phone screens, including calendar and group browsing. Use **Me → Use PC interface** to return. Native mode also opens if the shared interface fails to start.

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
2. Use a QR text reader to copy the code from the PC, or transfer the entire text privately. Paste it in VRCX Mobile and tap **Connect and sync**. Keep the code secret and clear the clipboard. It authenticates the session and pins its TLS certificate.
3. Browse and search people, favorite groups, worlds, avatars, local memos and the most recent 200 visits and friend events. Scroll the filter bar sideways to see every category. Cached VRChat notes and activity are read-only. Local favorites, visits and memos are shared across accounts in the same PC database.
4. Tap a record in the library or **PC memo** on a live person, world or avatar. Clear the text to delete it. Saving queues the edit. The library syncs on opening and every two minutes while visible. Automatic sync also runs on the signed-in main screen for the matching account. Tap **Sync** for an immediate exchange. The queue holds 50 edits of up to 4,096 characters each. Use **Pending** to resolve changes made on both devices.
5. Stopping sync, signing out or restarting the desktop revokes the code. Tap **PC** and paste the new one. Pending edits for the same account are preserved and sent when you reconnect. Only connect to your own PC.

The mobile library and pairing code are encrypted together with a device-protected key. **PC → Forget PC and erase local data** removes the phone's copy, including unsent changes. Use this before switching the paired account. An **Edit VRChat note** action updates the online account. **PC memo** edits go only to the paired database. VRChat favorites and local PC favorites are separate.

## Offline checks

Run `dotnet run --project tests/MobileApi` from the repository root. This tests login, session restore and expiry, requests, data mapping, feed parsing, rate limiting, account checks and the encrypted library with an offline HTTP fixture and temporary storage. The production app does not include that fixture. The PC branch has a separate loopback integration test under `tests/MobileSync`.

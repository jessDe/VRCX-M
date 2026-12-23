# VRCX Mobile

This branch adds a .NET 10 MAUI companion. Open **Mobile/VRCX.Mobile.csproj** in your IDE. The original desktop files remain in the checkout for reference. Build the desktop app from the **PC** branch.

## Build Android

Install the .NET 10 SDK, MAUI Android workload, Android SDK with platform 36, and JDK 21. Run from this directory so the SDK selector in global.json applies.

```sh
dotnet workload install maui-android
dotnet build VRCX.Mobile.csproj -f net10.0-android -c Debug -p:TargetFrameworks=net10.0-android
```

Install the **-Signed.apk** in `bin/Debug/net10.0-android/` on a test device. This is a debug build with the assemblies embedded. For distribution, set your own application ID and configure release signing with your own keystore outside Git.

## Build iOS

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

## Connect

1. On a trusted Wi-Fi network, open the PC branch of VRCX and sign in. In **Settings → Integrations → Mobile sync**, choose the PC's private IPv4 address and click **Start sync**. Permit TCP 47853 on that private network if necessary.
2. Use a QR text reader to copy the code from the PC, or transfer the entire text privately. Paste it in VRCX Mobile and tap **Connect and sync**. Keep the code secret and clear the clipboard. It authenticates the session and pins its TLS certificate.
3. Browse and search people, favorite groups, worlds, avatars, local memos and the most recent 200 visits and friend events. Scroll the filter bar sideways to see every category. Cached VRChat notes and activity are read-only. Local favorites, visits and memos are shared across accounts in the same PC database.
4. Tap a person, world or avatar to edit a local memo. Saving queues it on the phone. Clear the text to delete it. Tap **Sync** to apply queued edits and refresh the library, or wait for the two-minute refresh while the library is open. The app also syncs at launch. The queue holds 50 edits of up to 4,096 characters each. Use **Pending** to resolve changes made on both devices.
5. Stopping sync, signing out or restarting the desktop revokes the code. Tap **PC** and paste the new one. Pending edits for the same account are preserved and sent when you reconnect. Only connect to your own PC.

The mobile library and pairing code are encrypted together with a device-protected key. The account must match before queued edits are sent. **PC → Forget PC and erase local data** removes the phone's copy, including unsent changes. Use this before switching accounts. No VRChat credentials are needed on the phone.

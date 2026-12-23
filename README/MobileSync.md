# Sync with VRCX Mobile

Build the desktop app from the **PC** branch using the usual VRCX build process. Build the companion from the **Mobile** branch using its Mobile/README.md. Use matching versions of both apps.

On Windows x64, with .NET 10 and Node.js 24.15 or later installed, run the following from the repository root.

```powershell
npm.cmd ci
npm.cmd run prod
dotnet build Dotnet/VRCX-Cef.csproj -p:Platform=x64 -c Release
```

Run `build/Cef/VRCX.exe` with its dependencies and HTML directory in place.

1. Sign in on the PC and connect both devices to the same trusted private network.
2. Open **Settings → Integrations → Mobile sync**. Select the PC's Wi-Fi or Ethernet IPv4 address and click **Start sync**. If prompted, allow inbound TCP 47853 on your private network only. Avoid port forwarding.
3. On the phone, use a camera or QR text reader to copy the code, or transfer the entire text privately. Paste it in VRCX Mobile and connect. Hide the code on the PC and clear it from your clipboard.
4. Use **Sync** to refresh and send queued memo changes. After **Stop sync**, logout, or a PC restart, start a new session and replace the old code on the phone. This preserves offline edits for the same account.

Anyone with the code and network access can read the shared data and change local memos. The code includes a random session secret and a SHA-256 pin for the session's self-signed TLS certificate. The listener binds only to the selected private interface. Stopping the listener revokes access but leaves previously downloaded copies on the phone. Use **Forget** on the phone to erase its copy.

## Data

Every sync refreshes the selected account's friend list, trust levels and cached VRChat notes, plus database-wide favorite friends, worlds and avatars, their available names and groups, and local memos. The latest 200 combined visits, friendship events and online/offline events include names and times. Visits, local favorites and memos can span multiple accounts sharing one database. No login sessions, API keys, instance URLs, images or raw database files are transferred.

Only local user, world and avatar memos are writable. Changes are checked against the text last seen on the phone in a SQLite transaction. Conflicting edits stay on the phone for review. Reopen an already open detail dialog to see updated text. Keep a database backup before first use.

## Verification

Run `dotnet run --project tests/MobileSync` from the PC branch. This runs the actual server and phone client over loopback against a temporary SQLite database initialized from the app's schema.

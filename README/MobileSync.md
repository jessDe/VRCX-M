# Sync with VRCX Mobile

Build the desktop app from the **PC** branch using the usual VRCX build process. Build the companion from the **Mobile** branch using its Mobile/README.md. Use matching versions of both apps.

On Windows x64, with .NET 10 and Node.js 24.15 or later installed, run the following from the repository root.

```powershell
npm.cmd ci
npm.cmd run prod
dotnet build Dotnet/VRCX-Cef.csproj -p:Platform=x64 -c Release
```

Run `build/Cef/VRCX.exe` with its dependencies and HTML directory in place.

## Docker server

Follow `SERVER.md` on the **Server** branch and run `docker compose exec server dotnet VRCX.Server.dll code` on your Docker host. In **Settings → Integrations → Mobile sync → Docker server**, paste that private code and select **Connect and merge**. Keep the PC and phone on the trusted LAN. The PC uses an outbound connection, so you only need the listening port on Docker. Choose **Show server QR** for the phone. Either client can work while the other is closed.

The PC saves the pairing per account using Windows user protection or a user-only file on Linux. It reconnects at login and syncs about every two minutes. Use **Sync now** for an immediate exchange. Conflicting memos appear with **Keep PC** and **Keep server** choices. **Disconnect and forget** removes the saved link and keeps merged records. The server may continue tracking even if both clients sign out.

## Direct phone sync

1. Sign in on the PC and connect both devices to the same trusted private network.
2. Open **Settings → Integrations → Mobile sync**. Select the PC's Wi-Fi or Ethernet IPv4 address and click **Start sync**. If prompted, allow inbound TCP 47853 on your private network only. Avoid port forwarding.
3. Keep this page open. On the mobile welcome screen tap **Scan PC or server QR** and confirm the pairing. Check the code displayed on both devices and click **Approve matching code** on PC within two minutes. Only approve your own phone. VRChat issues it an independent login session. If already signed in, choose **PC → Scan PC or server QR** on the phone.
4. Use **Sync** to refresh and send queued memo changes. After **Stop sync**, logout, or a PC restart, start a new session and replace the old code on the phone. This preserves offline edits for the same account.

Anyone with the QR and network access can read shared data, add records and change local memos. The code includes a random session secret and a SHA-256 pin for the session's self-signed TLS certificate. The listener binds only to the selected private interface. Stopping the listener revokes pairing access. It leaves the phone's separate login and merged data intact. Forgetting the PC on the phone erases its encrypted library and pending drafts.

## Data

Back up the database before first use. Both signed-in devices merge Game Log history (including private instance identifiers), the active account's feed, friendship and notification history, avatar history, local favorites, prints, avatar tags and cached world and avatar metadata. PC Game Logs, favorites, memos, tags and caches are shared across accounts in one database. Batches can resume after interruption. Matching records are retained and missing durations filled. Deletions outside memo editing do not propagate, so items on the other device can reappear.

The offline library also shows friends, trust levels, cached VRChat notes and a 200-event activity preview. The underlying history merge has no 200-event limit. The signed-out library only syncs this snapshot and memo edits. Device settings, passwords, login cookies, raw files, live VRChat state and derived caches stay out of the merge.

Local user, world and avatar memo changes are checked against the text last seen on the phone in a SQLite transaction. Conflicting edits stay on the phone for review under **Pending**. Reopen an already open detail dialog to see updated text.

## Verification

Run `dotnet run --project tests/MobileSync` from the PC branch. This runs the actual server and phone client over loopback against a temporary SQLite database initialized from the app's schema.

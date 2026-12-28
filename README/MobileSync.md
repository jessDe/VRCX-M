# Sync with VRCX Mobile

When a paired Docker server confirms that live and profile tracking are running, it records the Feed. Clients show live previews and notifications, then refresh from the server at the next sync. Each client resumes recording after a failed sync, a report that tracking stopped, or roughly two and a half minutes without confirmation. During that interval an outage can leave a gap. Direct PC pairing and older servers keep client recording enabled. Game logs, memos, favorites and other sync data are unaffected.

After the first database sync, matching Feed observations from the same user within two seconds are treated as one event. An intervening state change starts a new event. Existing history is left intact. Update all connected clients and the server to apply the rule on each device.

Build the desktop app from the **PC** branch using the usual VRCX build process. Build the companion from the **Mobile** branch using its Mobile/README.md. Use matching versions of both apps.

On Windows x64, with .NET 10 and Node.js 24.15 or later installed, run the following from the repository root.

```powershell
npm.cmd ci
npm.cmd run prod
dotnet build Dotnet/VRCX-Cef.csproj -p:Platform=x64 -c Release
```

Run `build/Cef/VRCX.exe` with its dependencies and HTML directory in place.

## Docker server

Follow [SERVER.md](https://github.com/jessDe/VRCX-M/blob/Server/SERVER.md) to start Docker on a LAN or behind Cloudflare Tunnel. Use the server's `code` command with your chosen Compose file. In **Settings → Integrations → Mobile sync → Docker server**, paste that private code and select **Connect and merge**. Choose **Show server QR** for the phone. Either client can work while the other is closed.

The Cloudflare code uses WSS on port 443 with a second, pinned TLS connection inside it. The PC needs no cloudflared installation. After changing the hostname or switching modes, replace the saved pairing on each client. The LAN code still requires a trusted local network.

The PC saves the pairing per account using Windows user protection or a user-only file on Linux. It reconnects at login and syncs about every two minutes. Use **Sync now** for an immediate exchange. Conflicting memos appear with **Keep PC** and **Keep server** choices. **Disconnect and forget** removes the saved link and keeps merged records. The server may continue tracking even if both clients sign out.

### Test a tunnel locally

For development, build the Server branch as `vrcx-server:test`. Run the following in the PC checkout against a fresh disposable container. The test uses a loopback TLS proxy and a temporary certificate. It never needs a real DNS entry or tunnel token. It checks route restrictions, certificate pinning, authentication, two-way merge and conflicts.

```sh
docker run --rm -d --name vrcx-test -e VRCX_DOMAIN=sync.example.com -e VRCX_ACCOUNT=usr_22222222-1111-4444-9999-000000000001 -p 127.0.0.1:49183:8080 vrcx-server:test
# Wait for the server to start, then pass the test code through stdin.
docker exec vrcx-test dotnet VRCX.Server.dll code | dotnet run --project tests/MobileSync -- --docker 49183
docker stop vrcx-test
```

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

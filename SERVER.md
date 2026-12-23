# VRCX Server

Run one private VRCX database per VRChat account. Both clients connect directly to Docker over pinned TLS. Each keeps a local database, so either can go offline and sync later. Optional tracking records live VRChat friend activity even when both clients are closed. The server runs headlessly. Use the PC and Mobile apps for the interface.

## Start the server

Use the Server branch or extract the server source archive. Install Docker with Compose and use Linux containers. Give the Docker host a stable private IPv4 address. Use a separate Compose project and volume for each account.

1. Copy `.env.example` to `.env` next to `compose.yaml`.
2. Set `VRCX_HOST` to the Docker host's private LAN IPv4, for example `192.168.1.10`. Use the address visible to both clients. Set `VRCX_ACCOUNT` to the full `usr_...` ID in your VRChat profile URL. Set `VRCX_TRACKING=true` to enable optional tracking. Leave it false for sync only.
3. From that directory, run the following commands.

```sh
docker compose up -d --build
docker compose exec server dotnet VRCX.Server.dll status
docker compose exec server dotnet VRCX.Server.dll pair
```

The pair command prints a private QR and text code to your terminal. Use a dark terminal with enough width to avoid line wrapping. The `code` command prints just the text. Keep it private. Anyone with this code and access to the listener can read and modify shared records. Restrict TCP 47853 to trusted devices on your private network. Do not forward the port to the internet. This is a binary sync protocol with no browser interface.

## Connect both clients

Back up existing databases first. Use matching versions of the **PC** and **Mobile** branches. Avoid opening the same PC database with two VRCX processes.

- **PC** — Sign in as the configured account. Go to Settings → Integrations → Mobile sync → Docker server. Stop direct phone sync if running. Paste the server code and select **Connect and merge**. The client remembers the pairing and reconnects on login. **Show server QR** lets a phone scan from the PC screen. **Sync now** runs an immediate refresh. **Disconnect and forget** removes the saved link and leaves merged records intact.
- **Mobile** — Choose **Scan PC or server QR** on the welcome screen. Confirm the server address and account and complete the phone's independent device authorization at vrchat.com. If already signed in, open **PC** and scan there. To replace a pairing open the PC button inside the library. You can also paste the server code. The signed-out library only exchanges its snapshot and memo edits.
- Both apps refresh about every two minutes while active. Mobile sync pauses in the background. The computer can be off while the phone syncs.

The server merges existing Game Logs, feed, friendship and notification history, avatar history, cached world and avatar metadata, local favorites, prints, tags and local memos. The PC supplies cached names, trust levels and notes to the server's offline library. Those directory entries are a cache and may be stale. Changes to live VRChat account data still go through VRChat. Device preferences, account sessions, raw log files and private application settings are excluded from sync.

History is additive and uses the existing record keys. Events observed by two clients at slightly different times may appear twice. Most deletions do not propagate, so a favorite may reappear. For mismatched memos use **Keep PC** or **Keep server** in desktop sync settings, or review the phone's Pending tab. Memos up to 4,096 characters can be edited over sync. Some PC tables including local favorites, game logs, private instance identifiers and memos are database-wide and may include other accounts.

## Optional always-on tracking

With `VRCX_TRACKING=true`, recreate the service if the setting changed. Authorize the tracker separately from your phone or desktop.

```sh
docker compose up -d
docker compose exec server dotnet VRCX.Server.dll login
docker compose exec server dotnet VRCX.Server.dll status
```

Open the displayed VRChat device link, verify the code and approve using the configured account. The tracker checks for a session every few seconds and reconnects after network outages. It records online/offline transitions, shared friend locations, status changes, friend additions and removals from the VRChat WebSocket. Events missed while offline cannot be reconstructed. In-game proximity, players in your room and local game logs require a game client. Use the mobile log importer or PC log reader and sync afterwards.

To stop tracking and request session revocation, use `docker compose exec server dotnet VRCX.Server.dll logout`. For an expired session use logout then login again. Changing the tracking flag alone pauses tracking and retains its saved session. With tracking disabled the server does not need VRChat credentials.

## Data and maintenance

- The named volume `vrcx-data` contains SQLite, the TLS key, pairing secret and optional VRChat session. The container runs as an unprivileged user. Credential files are restricted to that user, stored on disk and readable by a host administrator. Protect the volume and encrypt backups. Never share a volume between accounts.
- To revoke all client codes, run `docker compose exec server dotnet VRCX.Server.dll rotate`, then `docker compose restart server`. Pair clients again. Codes also need to be updated if the LAN address changes. Rotation preserves history and the tracker session.
- Use `docker compose stop` before backing up the complete volume and `docker compose start` afterwards. A normal restart or image rebuild reuses the data. Avoid `docker compose down -v`, which removes the volume.
- `docker compose ps` shows health. The health check covers the sync process independently of VRChat availability. Use the status command to check authorization and connection state.
- Run `dotnet run --project Server.Tests` for offline identity and tracking checks. The PC branch includes a Docker integration check in `tests/MobileSync/ServerCheck.cs` that requires an isolated disposable test server.

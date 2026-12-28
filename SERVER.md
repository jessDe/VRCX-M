# VRCX Server

Run one private VRCX database per VRChat account. Both clients connect directly to Docker over pinned TLS. Each keeps a local database, so either can go offline and sync later. Optional tracking records live VRChat friend activity even when both clients are closed. The server runs headlessly. Use the PC and Mobile apps for the interface.

Choose **Cloudflare Tunnel** for access away from home or **LAN** for local access. Both modes use the same named volume when run from the same directory with the same Compose project name. Back up the volume before switching. Stop the previous service with `docker compose down` before editing `.env`. Never use `down -v` during migration. Re-pair both clients after switching.

## Cloudflare Tunnel

Use the updated PC and Mobile apps (Mobile 1.3 or later). Choose a dedicated hostname in a domain you manage in Cloudflare, for example `sync.example.com`. This setup also works with the root domain if nothing else uses it.

1. Copy `.env.example` to `.env` if needed. Set `VRCX_ACCOUNT` to your full VRChat `usr_...` ID. Keep your existing tracking preference. Enable these lines in `.env` and replace the hostname.

   ```dotenv
   COMPOSE_FILE=compose.cloudflare.yaml
   VRCX_DOMAIN=sync.example.com
   COMPOSE_PROFILES=tunnel
   ```

2. In Cloudflare, create a remotely managed [Cloudflare Tunnel](https://developers.cloudflare.com/cloudflare-one/networks/connectors/cloudflare-tunnel/) with a **cloudflared** connector. Save only its tunnel token in `cloudflared-token.txt` next to the Compose file. Keep this file private. The container reads it as a secret. On Linux, ensure container UID 65532 can read the file, for example by setting its group to 65532 with mode 0640.
3. Add a published application route for the same hostname. Select **HTTP** and enter **vrcx-origin:8080** as the service. Leave path and HTTP Host Header override empty. Keep [WebSockets](https://developers.cloudflare.com/network/websockets/) enabled. Use a dedicated hostname without interactive Cloudflare Access login or browser challenges on the WebSocket path. The native clients cannot complete browser challenges.
4. Run these commands in the directory containing `.env` and wait for the connector to show healthy in Cloudflare.

```sh
docker compose up -d --build
docker compose ps
docker compose exec server dotnet VRCX.Server.dll pair
```

Follow **Connect both clients** below. Confirm the hostname in the phone prompt. A tunnel pairing starts with `vrcx4|`. LAN server codes start with `vrcx3|`. Test from mobile data by changing a memo on one client and selecting **Sync now** on the other.

### Using an existing connector

Leave `COMPOSE_PROFILES` unset and omit the token file when running your own connector. Choose one of these arrangements.

- **Existing cloudflared Docker container** — Start the server with `docker compose up -d --build`. Attach the connector to the server's Compose network, for example `docker network connect <project>_default <connector-container>`. Add that network to the connector's Compose configuration to persist across recreations. Route to `http://vrcx-origin:8080`.
- **Native cloudflared on the same host** — Set `COMPOSE_PATH_SEPARATOR=,` and `COMPOSE_FILE=compose.cloudflare.yaml,compose.host.yaml` in `.env`. This adds a loopback-only port. Run `docker compose up -d --build`. Route to `http://127.0.0.1:47854`.

### What is exposed

The bundled configuration publishes no Docker ports. No router port forwarding is required. Clients use `wss://sync.example.com/vrcx/sync` over port 443. Cloudflare sees connection metadata and terminates the outer WebSocket TLS. A second TLS connection inside it checks the server certificate against the QR before sending the pairing token or records. No sync secret is included in the URL or HTTP headers. The public endpoint accepts connection attempts from the internet. Keep the pairing code as private as a password. Rotate it if leaked. Consider rate limiting repeated upgrade attempts at the edge.

Opening the hostname in a browser should return 404. Only the exact WebSocket route with the configured host is accepted. For connection failures, check that the hostname matches `VRCX_DOMAIN`, verify the service URL and Docker network, then check for Access redirects or challenges. Server health alone does not test the public route.

## LAN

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

If the terminal QR is hard to scan, the **Show server QR** button in a paired PC client displays the same code. Alternatively, in a private directory on the Docker host run the following command and open the resulting file locally in your browser.

```sh
docker compose exec -T server dotnet VRCX.Server.dll pair-image > pairing.html
```

The HTML contains a private pairing image and works offline. Scan it with VRCX Mobile, then delete the file. Anyone with a copy can access your synced data. Avoid shared or web-accessible folders and cloud photo backups. Keep this pairing QR separate from the temporary VRChat approval QR printed by `login-device`.

Back up existing databases first. Use matching versions of the **PC** and **Mobile** branches. Avoid opening the same PC database with two VRCX processes.

- **PC** — Sign in as the configured account. Go to Settings → Integrations → Mobile sync → Docker server. Stop direct phone sync if running. Paste the server code and select **Connect and merge**. The client remembers the pairing and reconnects on login. **Show server QR** lets a phone scan from the PC screen. **Sync now** runs an immediate refresh. **Disconnect and forget** removes the saved link and leaves merged records intact.
- **Mobile** — Choose **Scan PC or server QR** on the welcome screen. Confirm the server address and account and complete the phone's independent device authorization at vrchat.com. If already signed in, open **PC** and scan there. To replace a pairing open the PC button inside the library. You can also paste the server code. The signed-out library only exchanges its snapshot and memo edits.
- Both apps refresh about every two minutes while active. Mobile sync pauses in the background. The computer can be off while the phone syncs.

The server merges existing Game Logs, feed, friendship and notification history, avatar history, cached world and avatar metadata, local favorites, prints, tags and local memos. The PC supplies cached names, trust levels and notes to the server's offline library. Those directory entries are a cache and may be stale. Changes to live VRChat account data still go through VRChat. Device preferences, account sessions, raw log files and private application settings are excluded from sync.

After the first database sync, matching Feed observations from the same user within two seconds are treated as one event. An intervening state change starts a new event. Existing history is left intact. Update all connected clients and the server to apply the rule on each device.

History is additive and uses the existing record keys. Most deletions do not propagate, so a favorite may reappear. For mismatched memos use **Keep PC** or **Keep server** in desktop sync settings, or review the phone's Pending tab. Memos up to 4,096 characters can be edited over sync. Some PC tables including local favorites, game logs, private instance identifiers and memos are database-wide and may include other accounts.

## Optional always-on tracking

When a paired Docker server confirms that live and profile tracking are running, it records the Feed. Clients show live previews and notifications, then refresh from the server at the next sync. Each client resumes recording after a failed sync, a report that tracking stopped, or roughly two and a half minutes without confirmation. During that interval an outage can leave a gap. Direct PC pairing and older servers keep client recording enabled. Game logs, memos, favorites and other sync data are unaffected.

Set `VRCX_TRACKING=true` in `.env`. For the first sign-in, run these commands from a private interactive terminal in the Compose directory on the Docker host. The server signs in to VRChat separately from your phone or desktop.

```sh
docker compose up -d
docker compose exec server dotnet VRCX.Server.dll login
docker compose exec server dotnet VRCX.Server.dll status
```

Enter your VRChat username and password. If prompted, enter the six-digit code from your authenticator app or email. The password and code stay hidden as you type. Enter them only at the prompts. Keep them out of command arguments, `.env` and Compose files. The `login` command requires an interactive terminal, so leave off `-T`.

The server checks the signed-in user against `VRCX_ACCOUNT`. It saves only the session cookie in the data volume and reuses it across restarts. A working session from a previous version remains valid. If you see `waiting for login`, run `login`. If the session has expired, run `logout` followed by `login`. Wait a few seconds for the status to update. Signing in again leaves client pairing and history intact.

For browser approval, use `docker compose exec server dotnet VRCX.Server.dll login-device`. First [sign in to VRChat](https://vrchat.com/home/login) in your browser. Open the full link in that same browser, check the code and approve your own server. Leave the terminal open until it confirms authorization.

With tracking connected, Docker records the six client Feed categories even when both clients are closed. These are Online, Offline, GPS (shared locations), Status, Avatar and Bio. It also tracks friend additions and removals. Check for `VRChat tracking: connected` and `Profile tracking: running` in the status output.

The server reads live friend updates, checks the online and offline friend lists at startup and every six hours, and refreshes stale public profiles about once a day. The first observation of each profile field sets a baseline. Later changes include previous and current images, bio text and bio links. A separate worker resolves avatar metadata through VRChat, skips custom icons and backs off on rate limits. Pending avatar lookups and profile baselines survive a restart in the existing data volume. Only Feed records sync to the clients.

Updates depend on what VRChat makes visible. A profile edit may first appear on a later refresh. Multiple changes between observations or during outages cannot always be reconstructed. Both clients can still contribute local records. In-game proximity, players in your room and game logs require a game client.

To upgrade an existing installation, run the following in the same Compose project directory. Keep the existing volume and `.env`. No client update or new pairing is needed.

```sh
docker compose up -d --build --no-deps server
docker compose exec server dotnet VRCX.Server.dll status
```

To stop tracking and request session revocation, use `docker compose exec server dotnet VRCX.Server.dll logout`. For an expired session use logout then login again. Changing the tracking flag alone pauses tracking and retains its saved session. With tracking disabled the server does not need VRChat credentials.

## Data and maintenance

- The named volume `vrcx-data` contains SQLite, the TLS key, pairing secret and optional VRChat session. The container runs as an unprivileged user. Credential files are restricted to that user, stored on disk and readable by a host administrator. Protect the volume and encrypt backups. Never share a volume between accounts.
- To revoke all client codes, run `docker compose exec server dotnet VRCX.Server.dll rotate`, then `docker compose restart server`. Pair clients again. Codes also need to be updated if the LAN address changes. Rotation preserves history and the tracker session.
- Use `docker compose stop` before backing up the complete volume and `docker compose start` afterwards. A normal restart or image rebuild reuses the data. Avoid `docker compose down -v`, which removes the volume.
- `docker compose ps` shows health. The health check covers the sync process independently of VRChat availability. Use the status command to check authorization and connection state.
- Run `dotnet run --project Server.Tests` for offline identity and tracking checks. The PC branch includes a Docker integration check in `tests/MobileSync/ServerCheck.cs` that requires an isolated disposable test server.

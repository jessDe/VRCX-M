# VRCX Server

Run one private VRCX server per VRChat account. In Docker mode, the server owns the VRChat login, makes API requests, receives live events and records the Feed even with both clients closed. PC and Mobile provide the interface, a local database and device features such as game logs. They connect to Docker over pinned TLS. Use `VRCX_TRACKING=true` for account access.

## Upgrade to Docker account access

1. Use the existing Compose project directory and volume. Keep `.env` and your Cloudflare settings. Close the older clients and rebuild the service.

   ```sh
   docker compose up -d --build --no-deps server
   docker compose exec server dotnet VRCX.Server.dll status
   ```

2. If the tracker is waiting for login, run `docker compose exec server dotnet VRCX.Server.dll login` in a private terminal. An existing healthy VRChat session is reused.
3. Generate a fresh account pairing with `docker compose exec server dotnet VRCX.Server.dll pair`. Pair both updated clients with this code. Old pairing codes retain their database permissions and cannot access the VRChat API or live event stream. No history cleanup is needed.
4. Treat the new QR and text as an account credential. A holder can sync your data, send invites, edit your profile and perform other supported VRChat actions while the server is signed in. To invalidate every code, run `docker compose exec server dotnet VRCX.Server.dll rotate`, restart the service and pair both clients again.

## First installation

Choose **Cloudflare Tunnel** for access away from home or **LAN** for local access. Both modes use the same named volume when run from the same directory with the same Compose project name. Back up the volume before switching. Stop the previous service with `docker compose down` before editing `.env`. Never use `down -v` during migration. Re-pair both clients after switching.

## Cloudflare Tunnel

Use the updated PC and Mobile apps (Mobile 1.4 or later). Choose a dedicated hostname in a domain you manage in Cloudflare, for example `sync.example.com`. This setup also works with the root domain if nothing else uses it.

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

Use the repository root on `master` or extract the full source archive. Install Docker with Compose and use Linux containers. Give the Docker host a stable private IPv4 address. Use a separate Compose project and volume for each account.

1. Copy `.env.example` to `.env` next to `compose.yaml`.
2. Set `VRCX_HOST` to the Docker host's private LAN IPv4, for example `192.168.1.10`. Use the address visible to both clients. Set `VRCX_ACCOUNT` to the full `usr_...` ID in your VRChat profile URL. Set `VRCX_TRACKING=true` to enable optional tracking. Leave it false for sync only.
3. From that directory, run the following commands.

```sh
docker compose up -d --build
docker compose exec server dotnet VRCX.Server.dll status
docker compose exec server dotnet VRCX.Server.dll pair
```

The pair command prints a private QR and text code to your terminal. Use a dark terminal with enough width to avoid line wrapping. The `code` command prints just the text. Anyone with this code and access to the listener can control your VRChat account through Docker and modify shared records. Restrict TCP 47853 to trusted devices on your private network. Do not forward the port to the internet. This is a binary protocol with no browser interface.

## Connect both clients

If the terminal QR is hard to scan, the **Show server QR** button in a paired PC client displays the same code. Alternatively, in a private directory on the Docker host run the following command and open the resulting file locally in your browser.

```sh
docker compose exec -T server dotnet VRCX.Server.dll pair-image > pairing.html
```

The HTML contains a private account pairing image and works offline. Scan it with VRCX Mobile, then delete the file. Anyone with a copy can access your synced data and control the account. Avoid shared or web-accessible folders and cloud photo backups. Keep this pairing QR separate from the temporary VRChat approval QR printed by `login-device`.

Back up existing databases first. Build the [PC, Mobile and Docker profiles](README.md#vrcx-m-build-profiles) from the same commit. Avoid opening the same PC database with two VRCX processes.

- **PC** — Choose **Connect to Docker server** at login, paste the new code and connect. The client remembers the pairing and reconnects on startup. **Show server QR** lets the phone scan from a paired PC. **Sync now** runs an immediate refresh.
- **Mobile** — Choose **Scan PC or server QR** on the welcome screen. Confirm the server address and account. You can also paste the new code or use **Open QR image**. If already signed in, open the **PC** library to change the pairing. Signing into Docker mode uses the server session without a second VRChat login.
- Both apps refresh about every two minutes while active. Mobile sync pauses in the background. The computer can be off while the phone syncs.

The server merges existing Game Logs, feed, friendship and notification history, avatar history, cached world and avatar metadata, local favorites, prints, tags and local memos. The PC supplies notes, friend numbers and cached profile fields to the server's offline library. When tracking is enabled, Docker keeps the names and trust levels it has observed even if a returning PC has older data. Changes to live VRChat account data still go through VRChat. Device preferences, account sessions, raw log files and private application settings are excluded from sync.

Docker waits 170 seconds before confirming an Offline transition. Reconnecting within that interval cancels it. Pending transitions survive a server restart. Repeated Friend and Unfriend events are ignored until the relationship changes. On merge, matching observations are guarded for two seconds for Feed events and three minutes for friendship changes. An intervening reversal starts a new event. Existing history is left intact.

History is additive and uses the existing record keys. Most deletions do not propagate, so a favorite may reappear. For mismatched memos use **Keep PC** or **Keep server** in desktop sync settings, or review the phone's Pending tab. Memos up to 4,096 characters can be edited over sync. Some PC tables including local favorites, game logs, private instance identifiers and memos are database-wide and may include other accounts.

## Shared media cache

In Docker account mode, the server fetches VRChat images on demand. The first request for a photo, avatar, world thumbnail, badge or emoji can fill the cache for both apps. The same applies to supported Ogg media. Updated clients also keep the images they use locally across restarts. **Settings → Media → Local image cache** shows usage and lets you change each device's limit, which defaults to 128 MiB on mobile and 512 MiB on desktop. Clients only evict the least recently used images when a new one needs room. These limits are independent of the server cache. Standalone mode is unchanged.

The cache uses `/data/media-cache.sqlite` in the existing private volume. Rebuilding the container keeps it. Only a client with account access can request media through a signed-in server. The cache stores media bytes and hashed lookup keys separately from history. It does not store redirect links, live API data, or session credentials. Database sync never copies the cache.

The default budget is 10 GiB (10,240 MiB). Set `VRCX_MEDIA_CACHE_MB` in `.env` for LAN or Cloudflare and recreate the service to change it. Set it to `0` to stop reading and writing the cache while continuing to relay requests. This leaves any existing cache file in the volume. The limit covers media with a minimum charge of 4 KiB per item. Allow additional space for SQLite indexes and temporary transaction files.

Different versions, sizes and query strings have separate entries. Versioned file and image URLs last up to seven days, other URLs up to one hour. Shorter upstream limits take precedence. Responses marked `no-store` or `no-cache` bypass storage. When space runs low, Docker evicts the least recently used items. If the cache is unavailable the server still handles the download.

Run `docker compose exec server dotnet VRCX.Server.dll status` to check cache usage, hits and saves. The counters restart with the service. Treat backups containing this file as private.

## Optional always-on tracking

When signed in, Docker remembers when it first sees a friend in a visible instance, even while both apps are closed. Updated PC and mobile clients receive the same start time over their authenticated event connection. A client opening late can show the elapsed time immediately after receiving the snapshot. No new pairing is needed for an existing account-enabled connection.

The clock starts at the first observation. Docker cannot reconstruct the exact arrival of a friend who was already there when tracking began. A new instance or a confirmed departure starts a new visit. The server allows 170 seconds for a brief disconnect and resumes a saved visit after a restart once it sees the same instance again. Private or unknown locations do not expose a timer. Local game logs still supply times for players Docker cannot observe.

In Docker mode one server session handles VRChat API requests and distributes live events to both clients. The clients can show notifications and live previews. Server history arrives with sync. When Docker is unavailable, the clients keep local data and do not open a direct VRChat connection or take over Feed recording. The server must be running to collect events. Direct PC pairing and standalone operation still use their own VRChat sessions.

Pairing does not transmit the server login cookie, password or one-time code to the clients. The server only accepts supported VRChat operations and known media hosts. Authentication and session management remain on the host. Some features such as mobile file uploads remain unavailable. VRChat itself still connects independently when launched.

Set `VRCX_TRACKING=true` in `.env`. For the first sign-in, run these commands from a private interactive terminal in the Compose directory on the Docker host. The server signs in to VRChat separately from your phone or desktop.

```sh
docker compose up -d
docker compose exec server dotnet VRCX.Server.dll login
docker compose exec server dotnet VRCX.Server.dll status
```

Enter your VRChat username and password. If prompted, enter the six-digit code from your authenticator app or email. The password and code stay hidden as you type. Enter them only at the prompts. Keep them out of command arguments, `.env` and Compose files. The `login` command requires an interactive terminal, so leave off `-T`.

The server checks the signed-in user against `VRCX_ACCOUNT`. Ordinary `login` saves the session cookie and follows cookie replacements across restarts. It discards the password and one-time code. A working session from an older build remains usable. If status reports an expired session or `waiting for login`, sign in again. Pairing and history stay intact.

### Optional automatic sign-in

After rebuilding the server, use this command once in a private terminal on the Docker host. It also works when upgrading a session saved by a previous version. Enter your username, password and any requested six-digit code at the prompts.

```sh
docker compose exec server dotnet VRCX.Server.dll login --remember
```

Allow a few seconds, then run `docker compose exec server dotnet VRCX.Server.dll status`. Look for `Automatic sign-in: enabled` and `VRChat tracking: connected`. Neither client needs a new pairing for this update.

`2FA cookie: saved` confirms Docker stored VRChat's separate `twoFactorAuth` cookie. Docker sends it with the username and password when it needs a replacement session. VRChat decides whether to accept it. If status shows `not saved` or `expired`, the current session can still work, but VRChat may ask for a new code at the next sign-in.

If an older build reported `The tracking session changed` while you were entering a code and status shows `expired`, rebuild and run `login --remember` again. You can leave the old session and client pairings in place.

- Docker keeps using the current session until it expires or VRChat rejects it. A rejected request triggers a check of the signed-in account. Docker never automatically resends a client action such as sending an invite.
- When a replacement session is needed, Docker uses the protected username and password and any valid remembered-device cookie issued by VRChat. The six-digit code is never saved. A remembered device can expire or be revoked. If status requests verification or reports rejected credentials, run `login --remember` interactively again. The server pauses automatic sign-in until you do. Temporary network failures and rate limits cause a delayed retry.
- The protected login and its ASP.NET Core Data Protection keys are stored in the private `vrcx-data` volume. Anyone with the entire volume or a full backup can recover the login. Protect the Docker host and encrypt backups. Credentials stay out of SQLite, pairing codes, sync and client replies.
- Run `docker compose exec server dotnet VRCX.Server.dll logout` to remove the saved login and request session revocation. To continue tracking without storing a password, use regular `login` afterward.

### Browser login and tracking

For browser approval, use `docker compose exec server dotnet VRCX.Server.dll login-device`. First [sign in to VRChat](https://vrchat.com/home/login) in your browser. Open the full link in that same browser, check the code and approve your own server. Leave the terminal open until it confirms authorization.

With tracking connected, Docker records the six client Feed categories even when both clients are closed. These are Online, Offline, GPS (shared locations), Status, Avatar and Bio. It also records friend additions, removals, display name changes and trust level changes in the Friend Log. Check for `VRChat tracking: connected` and `Profile tracking: running` in the status output.

Update Docker before updating the clients. In Docker account mode, only the server writes new display name and trust level changes. PC and Mobile show the previous and current values in the Friend Log after sync, including changes collected while both apps were closed. Standalone and database-only pairings keep their existing local tracking behavior. Existing history is preserved.

The server reads live friend updates, checks the online and offline friend lists at startup and every six hours, and refreshes stale public profiles about once a day. It also checks the friend data VRChat returns through the server when a client requests it. The first known value of each field sets a baseline, including the first trust level after upgrading. A missing rank on a limited friend list leaves the last known rank unchanged.

A separate worker resolves avatar metadata through VRChat, skips custom icons and backs off on rate limits. Pending avatar lookups and profile baselines survive a restart in the existing data volume. The private snapshots stay on the server. Feed and Friend Log entries sync to the clients.

Updates depend on what VRChat makes visible. A profile edit may first appear on a later refresh. Multiple changes between observations or during outages cannot always be reconstructed. In-game proximity, players in your room and game logs require a game client.

For routine rebuilds after the account pairing upgrade, run the following in the same Compose project directory. Keep the existing volume and `.env`. The current account pairing survives a restart.

```sh
docker compose up -d --build --no-deps server
docker compose exec server dotnet VRCX.Server.dll status
```

Changing the tracking flag alone pauses tracking and retains the saved session and any remembered login. Use `logout` to forget them.

## Data and maintenance

- The named volume `vrcx-data` contains SQLite, the TLS key, pairing secret and optional VRChat session. The container runs as an unprivileged user. Credential files are restricted to that user, stored on disk and readable by a host administrator. Protect the volume and encrypt backups. Never share a volume between accounts.
- To revoke all client codes, run `docker compose exec server dotnet VRCX.Server.dll rotate`, then `docker compose restart server`. Pair clients again. Codes also need to be updated if the LAN address changes. Rotation preserves history and the tracker session.
- Use `docker compose stop` before backing up the complete volume and `docker compose start` afterwards. A normal restart or image rebuild reuses the data. Avoid `docker compose down -v`, which removes the volume.
- `docker compose ps` shows health. The health check covers the sync process independently of VRChat availability. Use the status command to check authorization and connection state.
- Run `dotnet run --project Server.Tests` for offline identity and tracking checks. The [Docker integration check](README/MobileSync.md#test-a-tunnel-locally) uses a disposable test server.

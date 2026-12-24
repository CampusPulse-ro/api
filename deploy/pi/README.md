# Deploying to the Raspberry Pi

Two environments run on the Pi, each a systemd service behind nginx with its own user and database:

| | stage | prod |
|---|---|---|
| URL | https://campuspulse-api-stage.thorsp.net | https://campuspulse-api.thorsp.net |
| Deployed by | a green `ci.yml` run of a push to `main`, if it's newer than the live one | a green `release.yml` run for a `vX.Y.Z` release on `main`, newer than the live one |
| Service / user | `campuspulse-api-stage` as `campuspulse-stage` (127.0.0.1:5093) | `campuspulse-api` as `campuspulse-prod` (127.0.0.1:5092) |
| Database | `campuspulse_stage` | `campuspulse_prod` |

## How a deploy happens

There is **no self-hosted runner**: the repo is public, and a Pi runner that public repos can use
would let a fork PR run code on the Pi. Instead the Pi pulls:

1. `ci.yml` finishes on `main`, or `release.yml` finishes after a release is published.
2. GitHub sends a signed `workflow_run` webhook. pi-control checks the signature (its own secret),
   accepts only a successful run of one of those two workflow **files** in this repo, and starts
   `campuspulse-deploy`.
3. [`campuspulse-deploy`](campuspulse-deploy) trusts nothing it was given. It re-reads the run from
   GitHub (repo, workflow file, event, ref, conclusion, commit), deploys stage only when the commit is
   newer than the live one, and prod only for a release that isn't a pre-release or draft, whose commit is on
   `main`, and that is newer (in version order) than the live one. For prod it also verifies both
   files' **build attestation**: signed by GitHub for exactly `release.yml` at that tag and commit, so a
   file swapped into the release afterwards is refused.
4. It installs the build into a staging folder (root-owned, read-only for the app), runs the
   migrations as a sandboxed one-off unit under the environment's user, moves the release into
   `releases/<version>`, switches `current`, restarts the service and checks `/health/ready` (which
   touches the database) and that the process really runs from the new folder. If that fails it goes
   back to the release that was live before.
5. Every failure, rollback and prod deploy is posted to Discord.

The script is installed **by hand** and never by a webhook, so a bad build can't change how deploys
run. After changing it, install it again:

```bash
sudo install -m 755 deploy/pi/campuspulse-deploy /usr/local/bin/campuspulse-deploy
```

## Operating

```bash
campuspulse-deploy rollback stage                    # back to the healthy release before the live one
campuspulse-deploy stage <ci-run-id> <sha> --force   # deploy a green main run that isn't newer than the live one
campuspulse-deploy prod <release-run-id> vX.Y.Z --force  # redeploy an older release
journalctl -u campuspulse-api-stage -f               # the service's own output
campuspulse-import-timetable stage --overrides overrides.yaml --dry-run Timetable*.xlsx  # the timetable import
```

- **The timetable import** ([`campuspulse-import-timetable`](campuspulse-import-timetable),
  [docs/timetable-import.md](../../docs/timetable-import.md)) runs `CampusPulse.Api import-timetable`
  from the environment's live release, as a sandboxed one-off unit under its user with its env file,
  like the migrations. The workbooks and the overrides file go into a private folder for the run and
  are deleted after it. Installed by hand like the deploy script:
  `sudo install -m 755 deploy/pi/campuspulse-import-timetable /usr/local/bin/campuspulse-import-timetable`.
  Always `--dry-run` first. Exit 2 means refused, nothing written: students would lose a group, a
  chosen subject, a picked slot or much of their group's week, or a listed sheet is missing (the output
  says which). Re-run with `--force` once that's intended.
- **What the Pi's nightly backup has** (`pibackup`): both databases (a dump), and `/srv/campuspulse` with the env files
  (`/srv/campuspulse/.config`) and the logs. **Not in it, on purpose:** the Campus Virtual keys (next section: after a restore
  every student connects Campus Virtual once more), the releases (redeploy them) and `/var/cache` (made again).
  **To restore** everything, or one environment while the other runs: the Pi's `~/scripts/pi-backup/README.md`, "CampusPulse" (tried).
- **After changing a unit** under `deploy/pi/`, install it by hand:
  `sudo install -m 644 deploy/pi/campuspulse-api{,-stage}.service /etc/systemd/system/ && sudo systemctl daemon-reload`. The
  running service keeps its old settings until its next restart or deploy, except `Restart=`, which counts at once.

- **Don't release to production while an exam or test runs on Campus Virtual.** A deploy restarts the API, and an attempt's last answers
  are built from what the running one has read of it: an answer to a question it hasn't read since its start is left out when the
  time is up. What was saved before counts.
- **A rollback restores code, not schema.** Migrations must keep working with the previous release:
  expand first (add), contract in a later release (remove). See the main README.
- Each environment keeps a history (`/srv/campuspulse/apps/api-<env>/history`) of the releases that
  passed their checks. Rollback walks it backwards, never picks a release that failed, and skips one
  a rollback already left (until it's deployed again). A failed rollback goes back to where it
  started. The newest five healthy releases are kept.
- Every run, by webhook or by hand, appends to `~/.local/state/campuspulse-deploy/deploy.log` (with
  the lock and scratch space) of the user running it; pi-control's `logs/campuspulse_deploy.log` also
  has the webhook-started ones.

## Isolation

- Each environment has its own Unix user, so stage code can't read prod's process or files.
- Releases are owned by root and read-only for the app. The app can write only its log folder.
- The env files `/srv/campuspulse/.config/campuspulse/api-{stage,prod}.env` are root-only (0600).
  systemd reads them before dropping privileges, both for the service and for the migration unit, so
  the database password never appears in a command line.
- The units carry systemd's sandboxing (`ProtectSystem=strict`, `SystemCallFilter=@system-service`,
  no capabilities, and so on); `MemoryDenyWriteExecute` is left out because .NET's JIT needs it off.
  `/srv`, `/mnt` and `/nas` are hidden except the environment's own releases (read-only) and log
  folder. The migration unit gets the same sandbox.
- **Network guard** ([`netguard.nft`](netguard.nft); loaded by
  [`campuspulse-netguard.service`](campuspulse-netguard.service), again by each unit before it starts,
  and by the deploy right before migrations): **deny by default**. The two app users may only answer
  connections made to them (nginx), reach their Postgres on 127.0.0.1:5435, and use the egress proxy on
  127.0.0.1:8899 (see [Egress proxy](#egress-proxy)). No other local service,
  no LAN or tailnet, and no public internet either: the Pi's own public IP comes back through the
  router's hairpin NAT looking like LAN traffic, so "public only" isn't safe. A feature that needs an
  outside service (push notifications, error reporting) adds its host to the proxy's allow-list, never a
  rule here. The
  units also drop `AF_UNIX`, so world-writable local sockets are out of reach.

## Egress proxy

The guard lets the app users reach nothing outside the Pi. For the few services the API does need, it
goes through **tinyproxy** on `127.0.0.1:8899` ([`tinyproxy.conf`](tinyproxy.conf)): HTTPS (CONNECT to
port 443) only, default-deny, to hosts listed in [`egress-allow`](egress-allow) as `^host:443$`
(`FilterURLs On`: plain-HTTP requests never match, so they're refused too). Today that's
`login.microsoftonline.com` (sign-in metadata and keys), `exp.host` (Expo's push API: sending
notifications and reading their receipts), `api.resend.com` (sign-in codes by email), `cv.upt.ro` (Campus Virtual,
with each student's token: #86), and `cs.upt.ro` / `www.aut.upt.ro` (the AC departments' public staff pages, read weekly
for teachers' work addresses: #86). The env files set
`HTTPS_PROXY=http://127.0.0.1:8899` and `NO_PROXY=127.0.0.1,localhost`. On Linux, .NET's `HttpClient.DefaultProxy` is read from exactly these
variables, and the API's clients don't set a proxy of their own (a test checks the push client keeps the
default). Anything that bypassed the proxy would be refused by the guard and fail loudly.

**Installing a new allow-list line is a manual step**, like the units: merging a PR that adds a host to
`egress-allow` changes nothing on the Pi until someone runs the install below. Until then, requests to that
host are refused (for push: the test notification answers 502 and receipt checks log a warning; for Resend:
`POST /auth/email/start` answers 503 `email-unavailable` and logs `Resend couldn't be reached`).

To allow a new host (push notifications, error reporting): add one `^host\.name:443$` line to `egress-allow` in
the same PR as the feature, then on the Pi `sudo install -m 644 deploy/pi/egress-allow
/etc/tinyproxy/campuspulse-allow && sudo systemctl restart tinyproxy`. Don't widen the guard instead.

The proxy itself is confined by the guard too (user `tinyproxy`: DNS on public resolvers only (8.8.8.8, 8.8.4.4,
1.1.1.1: the Pi resolves through NetworkManager's 8.8.8.8, and Tailscale's DNS is off, #116) and HTTPS to public
addresses only), and logs every tunnel as `CONNECT host:443`. Known limits: stage and prod share
one proxy, `MaxClients 80`: each API process opens at most 32 tunnels to Campus Virtual (16 for calls and uploads,
`CampusVirtual__MaxConnections`, and 16 for downloads, `CampusVirtual__MaxDownloadConnections`; a large file holds one for as
long as it takes) plus a few to Microsoft, Expo and Resend, about 38 each, so one environment can't take every tunnel; tinyproxy 1.11 runs a thread per client, so idle tunnels cost little. A change to
[`tinyproxy.conf`](tinyproxy.conf) is installed by hand: `sudo install -m 644 deploy/pi/tinyproxy.conf
/etc/tinyproxy/tinyproxy.conf && sudo systemctl restart tinyproxy`; and the guard can't
tell the Pi's own public IP from any other public address, so the allow-list is what keeps the proxy
off the hairpin path.

## Campus Virtual key

The API keeps each student's Campus Virtual token encrypted with a key of its own (main README, *Campus Virtual*; #86):
one file per environment, readable only by that environment's service, **in no backup and no repository**. Losing it
costs nothing but every student connecting again once, so it has no copy anywhere.

- **Where:** `/srv/campuspulse/.config/campuspulse/campus-virtual-keys/{stage,prod}.keys`, root-only (folder 0700, files
  0600). The folder holds a `.nobackup` file: the Pi's nightly backup (`pibackup`, restic `--exclude-if-present
  .nobackup`) skips it, while the env files beside it stay backed up.
- **How the app gets it:** each unit loads it as a systemd credential and points the API at it:
  `LoadCredential=campus-virtual-keys:/srv/…/campus-virtual-keys/<env>.keys` and
  `Environment=CampusVirtual__KeyFile=%d/campus-virtual-keys`. systemd reads the file as root before dropping privileges
  and gives the service a private copy (`/run/credentials/<unit>/`, mode 0400, its user only), so the app user never needs
  `.config` and no other unit sees it. **A unit with this line doesn't start without the file**: create the files first.
- **Format:** one line per key, `<version>=<base64 of 32 random bytes>`; `#` comments. The highest version encrypts, every
  listed one decrypts.
- **Create (once per environment, before installing the units):**

  ```bash
  sudo install -d -m 700 -o root -g root /srv/campuspulse/.config/campuspulse/campus-virtual-keys
  sudo touch /srv/campuspulse/.config/campuspulse/campus-virtual-keys/.nobackup
  for env in stage prod; do
    sudo sh -c "umask 077; printf '1=%s\n' \"\$(openssl rand -base64 32)\" > /srv/campuspulse/.config/campuspulse/campus-virtual-keys/$env.keys"
  done
  ```
- **Rotate:** append `2=<new key>` to the file and restart the service. Rows move to version 2 as they are used; after 12
  weeks (every token has expired or moved) the `1=` line can go. A file without a row's version only makes that student
  connect again.
- **Check:** after a restart `/me/campus-virtual` answers (not 503 `campus-virtual-not-configured`), and the start logs no
  `CampusVirtual__KeyFile is NOT set`.

## Document converter

Office previews and students' own files as PDF (main README, *Office previews*; #86) come from LibreOffice headless,
run by systemd beside the API, never inside it:

- **How:** [`campuspulse-convert.socket`](campuspulse-convert.socket) listens on `127.0.0.1:5096` (`Accept=yes`,
  `MaxConnections=1`). Each connection starts one [`campuspulse-convert@.service`](campuspulse-convert@.service), which
  runs [`campuspulse-convert.py`](campuspulse-convert.py) with the connection as stdin and stdout: a header and the file
  in, the PDF out (the protocol is in the script). One conversion at a time for stage and prod together: systemd closes a
  second connection unanswered, and the API puts that job back in its queue (for up to 5 minutes).
- **Sandbox** (the service unit): a throwaway user (`DynamicUser`), no network (`PrivateNetwork`), the file system
  read-only but for its own `/tmp`, `/home`, `/srv`, `/mnt`, `/nas`, `/var/lib`, `/var/log`, `/var/cache` (but the font
  cache) and other data hidden, no capabilities, `@system-service` calls only, memory 1 GB without swap, 2 CPUs, 64
  tasks, 120 s (the script kills LibreOffice at 60 s). Each conversion gets a fresh LibreOffice profile with macros off.
  `systemd-analyze security campuspulse-convert@x.service` rates it 0.8 (SAFE). `ProcSubset=pid` is left out on
  purpose: LibreOffice refuses to start without `/proc`'s own files.
- **Who may connect:** only the two app users. The network guard ([`netguard.nft`](netguard.nft)) refuses any other
  local user's new connection to 5096 and lets the app users make theirs.
- **The cache:** each API unit's `CacheDirectory=campuspulse-<env>`, so `/var/cache/campuspulse-<env>` (0700, that
  environment's user): `previews/` (PDFs by content hash, at most `Converter__CacheMaxBytes`, 2 GiB, the least recently
  opened go first), `uploads/` (students' own files and their PDFs, 24 hours), `work/`. `/var/cache` is in no backup
  (`pibackup`'s `paths.conf`), and losing it only means converting again.
- **Logs:** `journalctl -u 'campuspulse-convert@*'` has one line per conversion (type, sizes, outcome, time; never a
  name or content); the API logs `Conversion (preview, pptx, 11758 B): ready in 2.9 s`.

**Installing it is a manual step**, like the units: until it is done, previews and conversions answer 503
`conversion-unavailable` (`off`) and everything else works as before. On the Pi, from a checkout of `main`:

```bash
# 1. LibreOffice without its GUI (impress is already there) and the fonts Office documents expect
#    (Carlito and Caladea have Calibri's and Cambria's metrics; Liberation, Arial's and Times's, is installed).
sudo apt install --no-install-recommends libreoffice-writer-nogui libreoffice-calc-nogui libreoffice-impress-nogui \
  fonts-crosextra-carlito fonts-crosextra-caladea
# 2. The converter: its script and units.
sudo install -D -m 644 deploy/pi/campuspulse-convert.py /usr/local/lib/campuspulse/campuspulse-convert.py
sudo install -m 644 deploy/pi/campuspulse-convert.socket deploy/pi/campuspulse-convert@.service /etc/systemd/system/
# 3. The guard (only the app users may connect), then the API units (the endpoint and their cache folder).
sudo install -m 644 deploy/pi/netguard.nft /etc/campuspulse/netguard.nft && sudo nft -f /etc/campuspulse/netguard.nft
sudo install -m 644 deploy/pi/campuspulse-api{,-stage}.service /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now campuspulse-convert.socket
sudo systemctl restart campuspulse-api-stage   # prod: at its next deploy, or restart it too
```

4. **nginx:** add the `location = /me/campus-virtual/conversions` block of
   [`nginx-campuspulse.conf`](nginx-campuspulse.conf) (50 MB bodies) to both server blocks of
   `/etc/nginx/sites-available/campuspulse` by hand (the live file also has the piguard line and certbot's, so don't
   copy it over), then `sudo nginx -t && sudo systemctl reload nginx`.

**Check:** `printf 'VERSION\n' | nc -q 2 127.0.0.1 5096` as yourself is refused (the guard; `sudo nft list table inet
campuspulse_guard` counts it), while the API's start logs no `Converter` error and a preview of an office file in the app
turns `ready`. `journalctl -u 'campuspulse-convert@*' -n 5` shows the conversion. After a LibreOffice upgrade or a part
added (apt), nothing needs doing: its version changes, and files that failed with the old one are tried again when
asked.

**Later (not built):** converting on ThorSPB as well. The protocol is plain TCP, so a second converter would only need a
`Converter__Endpoint` per host and a reachable, guarded port; but ThorSPB sleeps when idle and the Pi converts a typical
file in 1 to 3 seconds (more when it is busy), so a batch pre-conversion there (every office file of every course, ahead of the first ask)
waits until the Pi's queue is shown to be too slow.

## Request ids

nginx gives every request its own id and passes it to the app as `X-Request-Id`, ignoring any id the
client sent. The app returns it and puts it on every log line; nginx logs it as `rid=` in
`/var/log/nginx/campuspulse.access.log` ([`nginx-campuspulse-request-id.conf`](nginx-campuspulse-request-id.conf)),
so a request can be followed from nginx into the app's logs.

## Metrics

The API serves Prometheus metrics on a loopback-only listener of its own (main README, *Metrics*). **On in both
environments since v0.3.0**: each env file sets the port, and a restart picks a change up (no unit change: the API
binds `127.0.0.1:<port>` itself, next to `ASPNETCORE_URLS`):

```bash
Metrics__Port=9092   # prod; stage: 9093
```

then `curl -s http://127.0.0.1:9093/metrics` on the Pi. nginx proxies only 5092/5093, so the metrics port is never
public, and the API answers it only to loopback clients. The network guard needs nothing: the app only answers that
connection.

## One-time setup (already done; for a new machine)

- Users `campuspulse-stage` and `campuspulse-prod` (system, no shell, no home).
- `/srv/campuspulse/apps/api-{stage,prod}/` (root), `logs/{stage,prod}` (owned by each user, 0750),
  `.config/campuspulse/` (root, 0700).
- Postgres: [`postgres.compose.yml`](postgres.compose.yml) at `/srv/campuspulse/postgres/compose.yml`,
  bound to `127.0.0.1:5435`, with a role and database per environment, each open to its own role only:
  ```sql
  create role campuspulse_stage login password '…';
  create database campuspulse_stage owner campuspulse_stage;
  revoke all on database campuspulse_stage from public;  -- or every role can connect to it
  ```
  Dumped nightly with the Pi's other databases.
- Env files with `ConnectionStrings__Postgres` (quoted: it contains semicolons) and the CORS origins
  (`Cors__AllowedOrigins__0=…`).
- `/etc/campuspulse/netguard.nft` and `campuspulse-netguard.service` (enabled), then the units
  [`campuspulse-api.service`](campuspulse-api.service) and
  [`campuspulse-api-stage.service`](campuspulse-api-stage.service) in `/etc/systemd/system/`. Each
  stays disabled until its first successful deploy enables it.
- **The units are installed by hand, like the deploy script; a deploy never touches them.** After
  changing one, install it again and reload (the new settings apply at the next restart or deploy):
  `sudo install -m 644 deploy/pi/campuspulse-api{,-stage}.service /etc/systemd/system/ && sudo systemctl daemon-reload`.
  Their non-secret settings live in the unit (`ASPNETCORE_URLS`, `Logging__File__Path`, which must
  stay inside the unit's writable `BindPaths` folder or the API refuses to start); secrets stay in the
  env files.
- nginx: [`nginx-campuspulse.conf`](nginx-campuspulse.conf) (both names; DNS: CNAMEs to `thorsp.net`; TLS by
  certbot, cert `campuspulse`; bodies up to 1 MB, except Campus Virtual's submissions, forum posts and quiz attempts'
  writes (answers can carry an essay, an essay its attachments), up to 105 MB, which have their own `location`) and [`nginx-campuspulse-request-id.conf`](nginx-campuspulse-request-id.conf) in
  `/etc/nginx/conf.d/`.
- nginx's own errors (the API restarting during a deploy: 502; a timeout: 504; a body over a location's limit: 413) answer
  as the API's JSON problems with CORS headers, `X-Request-Id`, and `Retry-After` on a 502, so a browser sees the status
  instead of a CORS block (#108): [`nginx-campuspulse-errors.conf`](nginx-campuspulse-errors.conf), installed with
  `sudo install -D -m 644 deploy/pi/nginx-campuspulse-errors.conf /etc/nginx/snippets/campuspulse-errors.conf`, then the
  `include snippets/campuspulse-errors.conf;` line added by hand after `access_log` in both server blocks of
  `/etc/nginx/sites-available/campuspulse` (don't copy the repo file over the live one: it also has the piguard line and
  certbot's), then `sudo nginx -t && sudo systemctl reload nginx`. Check:
  `curl -si -X POST https://campuspulse-api-stage.thorsp.net/auth/refresh -H 'Origin: https://x.campuspulse-web.pages.dev' --data-binary @<(head -c 2000000 /dev/zero)`
  answers a 413 `application/problem+json` with `Access-Control-Allow-Origin: *`. `proxy_intercept_errors` stays off: the
  API's own errors pass through unchanged.
- tinyproxy: write [`tinyproxy.conf`](tinyproxy.conf) to `/etc/tinyproxy/` and [`egress-allow`](egress-allow) to
  `/etc/tinyproxy/campuspulse-allow` BEFORE `apt install tinyproxy -o Dpkg::Options::=--force-confold` (its
  default config listens on every interface), plus [`tinyproxy.service.d-campuspulse.conf`](tinyproxy.service.d-campuspulse.conf)
  as `/etc/systemd/system/tinyproxy.service.d/campuspulse.conf` (it starts only after the guard); the env
  files get `HTTPS_PROXY` / `NO_PROXY`.
- The repo webhook (event `workflow_run`) pointing at pi-control's `/gh/campuspulse-deploy`, with its
  own secret.

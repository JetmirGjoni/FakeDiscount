# Running FakeDiscount on a VM

This branch (`VM`) prepares the project to run unattended for months on a Debian/Ubuntu VM:
two systemd services (Web and Worker) behind nginx, with daily backups and log limits.

## What changed compared to `main`

| Problem on a long-running machine | What this branch does |
|---|---|
| File paths only worked with `dotnet run` from a project folder | All paths come from the `Paths` settings (`AppPaths.cs`); the VM uses `/var/lib/fakediscount` |
| Scrapes were queued every 3 h even if the last round wasn't done, so the queue could grow until memory ran out | The next round starts `Scraping:IntervalHours` after the previous one **finishes**; a store with unfinished tasks is skipped (`ScrapeTracker`, `SchedulingWorker`) |
| One hung page could stall all scraping forever | Each task has a hard limit (`Scraping:TaskTimeoutMinutes`, default 30). When it runs out the browser is killed and the products found so far are saved |
| Chromium crashes on small `/dev/shm`, leftover processes | `--disable-dev-shm-usage`, `await using` disposal, browser killed on cancel/shutdown, systemd cleans up anything left |
| Worker never used the retrained category model; training CSV grew forever | One shared model file (`Paths:ModelFile`). The Worker deduplicates the CSV and retrains daily when it changed; the classifier reloads the model when the file changes |
| Database never cleaned up or backed up | Daily: compacted backup (`VACUUM INTO`, keeps 7), WAL checkpoint, `PRAGMA optimize`. Both apps enable WAL |
| Logs (one line per product, every SQL query) would fill the disk | Per-product logs moved to Debug, EF Core SQL logs off, journald capped at 500 MB |
| Gemini cost unbounded | `Gemini:MaxRequestsPerDay` (default 5000 per app) across classifier, judge and embeddings |
| Matching loaded every product every 5 minutes | Skips the run when nothing is ungrouped |
| No way to tell a broken scraper or a dead Worker | Worker heartbeat + per-store "last good scrape" in `AppSettings`; `GET /health` returns 200/503 with details; daily warning in the log for stores with no products for 24 h |

## Deploying

**1. On your machine**, build a bundle (self-contained, so the VM needs no .NET install):

```bash
deploy/publish.sh linux-x64 --with-db
```

Use `linux-arm64` for an ARM VM. Leave out `--with-db` to start with an empty database.

**2. Copy it to the VM and install** (Debian 12 / Ubuntu 22.04+):

```bash
scp deploy/out/fakediscount-linux-x64.tar.gz you@vm:
ssh you@vm
tar xzf fakediscount-linux-x64.tar.gz && cd fakediscount-linux-x64
sudo ./install.sh
```

**3. Add the Gemini key** to `/etc/fakediscount/fakediscount.env` and restart:

```bash
sudo nano /etc/fakediscount/fakediscount.env
sudo systemctl restart fakediscount-worker fakediscount-web
```

**4. HTTPS:** set `server_name` in `/etc/nginx/sites-available/fakediscount` to your domain, then `sudo certbot --nginx -d your.domain`.

Upgrading is the same steps 1–2: `install.sh` keeps the database, the training data and the env file, and replaces the apps and `scrapers.json`.

### ARM VMs

There is no Chrome download for ARM Linux. Install Chromium (`sudo apt install chromium` on Debian) and set `Scraping__ChromiumPath=/usr/bin/chromium` in the env file. Avoid the Ubuntu snap package: it doesn't work from a systemd service.

## Day to day

| Task | Command |
|---|---|
| Status | `systemctl status fakediscount-worker fakediscount-web` |
| Follow the Worker log | `journalctl -u fakediscount-worker -f` |
| Health | `curl -s localhost/health` (only reachable from the VM itself) |
| Restore a backup | `sudo systemctl stop fakediscount-worker fakediscount-web`, copy a file from `/var/lib/fakediscount/backups/` over `fakediscount.db` (delete the `-wal`/`-shm` files), start again |

Point an uptime monitor (or a cron job that emails you) at `/health`: it returns 503 when the Worker has not written a heartbeat for 15 minutes or the database is unreachable, and lists each store's last successful scrape with a `stale` flag.

## Files on the VM

| Path | What |
|---|---|
| `/opt/fakediscount/{web,worker}` | The apps (replaced on upgrade) |
| `/var/lib/fakediscount/` | Database, backups, `scrapers.json`, training data, model, downloaded Chrome |
| `/etc/fakediscount/fakediscount.env` | Settings and the Gemini key (see `deploy/fakediscount.env.example`) |
| `/etc/systemd/system/fakediscount-*.service` | The services (`Restart=always`; Worker limited to 2 GB, Web to 768 MB) |

## Sizing

1 vCPU / 2 GB RAM is the minimum; 2 vCPU / 4 GB is comfortable, since headless Chrome is the heaviest part. Disk: a few GB is plenty (database + 7 backups + Chrome ~ 500 MB).

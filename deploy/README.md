# BulbsChat – Phase 5 Two-Node Deployment Guide

## Architecture (2 Debian Nodes + Dual-Drive Redundancy on Node 1)

| Node | SSH Target | Role | Storage Layout | Services |
|---|---|---|---|---|
| **Node 1 (`aurora`)** | `atlaeheam@192.168.100.100` | **Data Tier (2 Copies on 2 Separate Drives)** | **Drive 1 (`/var/lib/docker`)**: PostgreSQL 17 Primary (`:5432`) + MongoDB 8 Primary (`:27017`)<br/>**Drive 2 (`/mnt/data/bulbschat`)**: PostgreSQL 17 Hot-Standby Streaming Replica (`:5433`) + Continuous WAL Archive + MongoDB 8 Replica (`:27018`) + Nightly Backups (`pg_dump`, `pg_basebackup`, `mongodump`) | Docker Compose (`deploy/node1-data/docker-compose.node1.yml`) + Cron nightly backup |
| **Node 2** | `atlaeheam@192.168.100.101` | **Processing, Web, Caddy & CI/CD Runner** | `/opt/bulbschat/releases/<sha>`, `/opt/bulbschat/current`, `/opt/bulbschat/previous` | `bulbschat.service` (.NET 10 Razor Pages + SignalR on `127.0.0.1:5080`), `caddy` (HTTPS + WebSockets), GitHub Actions self-hosted runner (`bulbsrunner`), `BulbsChat.Generator` & Phase 6 `BulbsChat.LoadTest` |

---

## Step 1 – Deploy Data Tier on Node 1 (`192.168.100.100`)
```bash
ssh atlaeheam@192.168.100.100
git clone https://github.com/ShanailKamran/BulbsChat.git ~/BulbsChat
cd ~/BulbsChat
cp deploy/node1-data/.env.node1.example deploy/node1-data/.env.node1
nano deploy/node1-data/.env.node1   # Set strong POSTGRES_PASSWORD
bash deploy/node1-data/setup-node1.sh
```
Verify both physical drives hold live copies:
```bash
df -h /var/lib/docker /mnt/data
docker exec bulbschat-pg-primary psql -U bulbschat_admin -d bulbschat -c "SELECT state, sync_state, replay_lag FROM pg_stat_replication;"
```

---

## Step 2 – Deploy Processing, Caddy & Self-Hosted Runner on Node 2 (`192.168.100.101`)
1. Generate a GitHub Actions Runner registration token from:  
   `https://github.com/ShanailKamran/BulbsChat/settings/actions/runners/new`
2. Add GitHub Actions Secrets at `https://github.com/ShanailKamran/BulbsChat/settings/secrets/actions`:
   - `BULBSCHAT_DB_CONNECTION`: `Host=192.168.100.100;Port=5432;Database=bulbschat;Username=bulbschat_admin;Password=<PASSWORD>`
   - `BULBSCHAT_MONGO_URI`: `mongodb://192.168.100.100:27017,192.168.100.100:27018/bulbschat_nosql?replicaSet=rsBulbs`
   - `POSTGRES_PSQL_URI`: `postgresql://bulbschat_admin:<PASSWORD>@192.168.100.100:5432/bulbschat`
3. Run the Node 2 setup script:
```bash
ssh atlaeheam@192.168.100.101
git clone https://github.com/ShanailKamran/BulbsChat.git ~/BulbsChat
cd ~/BulbsChat
bash deploy/node2-app/setup-node2.sh \
  --db-password '<SAME_NODE1_PASSWORD>' \
  --repo-url 'https://github.com/ShanailKamran/BulbsChat' \
  --runner-token '<RUNNER_REG_TOKEN>'
```

---

## Step 3 – Automatic Deployment & Rollback Verification
- Merging/pushing to `main` triggers `.github/workflows/deploy.yml` on Node 2's self-hosted runner.
- `deploy-release.sh` keeps `/opt/bulbschat/previous` and automatically rolls back if `http://127.0.0.1:5080/health` does not return `Healthy`.

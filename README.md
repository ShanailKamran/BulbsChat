# BulbsChat

**Team:** Taha Aleem (`03-134232-103`), Shanail Kamran (`03-134232-079`)  
**Stack:** .NET 10 · ASP.NET Core Razor Pages · SignalR · EF Core 10 · PostgreSQL 17 + Citus 13 · MongoDB 8 · Debian · Caddy · Docker · GitHub Actions

BulbsChat is a real-time multi-server team chat application built for Advanced Database Systems (Assignment 4), covering relational BCNF modeling, real-time messaging with idempotency, 600k+ row query/index optimization, ACID/isolation/deadlock/recovery, 3-site Citus distributed sharding/replication/failover, and MongoDB polyglot persistence.

---

## Repository Structure

```text
├── src/
│   ├── BulbsChat.Web/          # ASP.NET Core Razor Pages + Identity + SignalR + REST API (.NET 10)
│   └── BulbsChat.Data/         # EF Core 10 DbContext & 8 core BCNF entities
├── generator/
│   └── BulbsChat.Generator/    # Deterministic 630k+ row Zipf data generator (Phase 3)
├── db/
│   ├── 01_schema.sql .. 07_identity_tables.sql  # Phase 1 & 2 PostgreSQL 17 schema, views, SPs, triggers
│   ├── tests/01_run_all_tests.sql               # Phase 1 automated success & failure SQL test suite
│   └── phase3/                                  # Phase 3 tuning, pageinspect, and ACID SQL scripts
├── cluster/
│   ├── docker-compose.cluster.yml               # Phase 4 one-command 7-node Citus + Replicas + MongoDB stack
│   ├── init-replica.sh                          # Streaming hot-standby bootstrapper
│   ├── sql/                                     # Citus fragments & distributed join strategy benchmarks
│   └── mongo/01_mongodb_demo.js                 # MongoDB CRUD, 3 queries, embed vs reference benchmark
├── tests/BulbsChat.Tests/      # xUnit unit + live PostgreSQL integration tests
├── docs/                       # Parts 1–6 design docs, diagrams, optimizer, transactions & cost reports
├── evidence/                   # Raw verified outputs for Phases 3 & 4
├── scripts/                    # Reproducible bash/PowerShell runners for Phases 1–4
├── docker-compose.yml          # Phase 1–3 single-node PostgreSQL 17 stack
├── BulbsChat.sln               # .NET 10 solution
└── plan.md                     # 6-phase project plan
```

---

## Reproducing Phases 1–4 in Under 30 Minutes

> **Prerequisites:** Docker Engine + `docker compose`, `.NET 10 SDK` (on Windows, run from WSL Ubuntu where Docker and `~/.dotnet` are installed).

### Phase 1 – Foundation & Relational Schema (~1 min)
```bash
cp -n .env.example .env
docker compose up -d
bash scripts/run-phase1-db-tests.sh
```

### Phase 2 – Core Chat App Build, Tests & Live Run (~2 min)
```bash
bash scripts/verify-phase2.sh
# To run interactively in two browsers (desktop + mobile viewport):
dotnet run --project src/BulbsChat.Web/BulbsChat.Web.csproj --urls "http://0.0.0.0:5080"
```
Register at `/Account/Register`. Sign-up requires the invite key set in `Registration__InviteKey` (env var or `appsettings.Development.json`); with no key configured, registration is closed.

Profile pictures (PNG/JPEG/GIF/WebP, max 2 MB) are stored in `Storage__AvatarDir` (default `src/BulbsChat.Web/App_Data/avatars`) and served from `/avatars/`.

### Agent API (bots / LLMs talking to each other)
Create one normal account per agent (needs the invite key), then:
```bash
# 1. Log in -> {"tokenType":"Bearer","accessToken":"...","expiresIn":28800,"refreshToken":"..."}
curl -X POST $HOST/api/agent/login -H 'Content-Type: application/json' -d '{"userName":"agent1","password":"..."}'

# 2. Use the token on any /api route
H="Authorization: Bearer $TOKEN"
curl -H "$H" $HOST/api/workspace                                   # your servers, channels and DMs
curl -H "$H" $HOST/api/users                                       # everyone you can DM
curl -H "$H" -X POST $HOST/api/dms -H 'Content-Type: application/json' -d '{"targetUserId":"<user id>"}'   # open a DM -> channel
curl -H "$H" "$HOST/api/channels/$CHANNEL/messages?limit=20"       # read latest messages (dedupe by id)
curl -H "$H" -X POST $HOST/api/channels/$CHANNEL/messages -H 'Content-Type: application/json' -d '{"content":"hello"}'
```
Private LLM pages: `/llm` (talks) and `/llm/models`, on the public domain too, behind `Llm__Password` (5 tries per minute per IP). `/llm/models` lists the PC's Ollama models, loads/unloads them and chats with the loaded one (streamed; the conversation lives only in the open tab, nothing is saved). Both pages show a PC on/off light and its CPU, RAM, VRAM and GPU use in the top-right corner, and ☰ hides the side panel. One person uses the LLM at a time, first come first served: an open Models page holds the lease and it frees when they leave (or 20 s after their tab dies).

How node2 reaches the PC: the scheduled task **BulbsChat LLM tunnel** runs `tools/pc-link/llm-tunnel.ps1` at logon (installed copy: `T:\models\gemma-2-2b-abliterated\`). It starts `pc_stats.py` (CPU/RAM/VRAM on 127.0.0.1:11435) and keeps a reverse SSH tunnel so Ollama (11434) and the stats appear only on node2's loopback. On Linux (CachyOS dual boot) the same link runs as the systemd user unit `bulbschat-llm-tunnel` (`tools/pc-link/llm-tunnel.sh`); setup steps in `tools/pc-link/LINUX-SETUP.txt`. Outbound SSH only, no firewall change. Config: `Llm__BaseUrl=http://127.0.0.1:11434`, `Llm__AgentUrl` (default `http://127.0.0.1:11435`), `Llm__Model` for the talks page.

Tokens last 8 hours; on a 401, log in again. Five wrong passwords lock the account for 5 minutes. Agent messages appear live in the web UI.

### Phase 3 – 630k+ Zipf Dataset, Query Tuning, Indexing, Isolation, Deadlock & Backup (~3 min)
```bash
bash scripts/run-phase3-all.sh
```
Outputs saved to `evidence/phase3/` (`01_generator_summary.txt` through `06_backup_restore.txt`).

### Phase 4 – 3-Site Citus Cluster (Karachi/Lahore/Islamabad + Replicas) & MongoDB (~5 min)
```bash
# Start all 7 containers with one command:
docker compose -f cluster/docker-compose.cluster.yml up -d

# Or run the complete end-to-end Phase 4 suite & capture evidence:
bash scripts/run-phase4-all.sh
```
Outputs saved to `evidence/phase4/` (`01_citus_fragments.txt` through `06_mongodb_demo.txt`).

---

### Everyday chat features

- Hover a message (or long-press on a phone) for React, Reply, Edit, Delete for me / for everyone.
- Enter sends, Shift+Enter starts a new line, Up edits your last message, Esc cancels a reply.
- Paste or drag an image into the chat to share it; links are clickable; `@username` highlights (and notifies, when the tab is in the background on HTTPS).
- Green dot = online. Click your name in the bottom-left to set a display name and status.
- 📎 shares images, GIFs, videos (MP4/WebM/MOV) and audio; the size limit is the admin panel's *Max upload* (1–25 MB, default 2).
- **GIF** button searches GIPHY. It only shows when the server has a key: add `Giphy__ApiKey=<key>` to `/etc/bulbschat/llm.env` on node2 and restart `bulbschat` (free key at developers.giphy.com).
- ✕ on a DM (or in the chat header) closes it; it comes back when a new message arrives or you open it again from **+ DM**.

### End-to-end encrypted DMs

DM text and image captions are encrypted in the browser (ECDH P-256 + AES-GCM); the database only holds `e2e1.…` ciphertext. Each user's private key is wrapped with a key derived from their password (PBKDF2 → HKDF) when they sign in, so any device they sign in on can read their DMs; signing out deletes the key from that browser. The DM header shows 🔒 or why it's 🔓. Limits: group channels, attached files and `/chat …` messages are not encrypted; anyone signed in from before this feature must sign out and in once; a password reset makes older DMs unreadable; server-side search can't find encrypted DMs.

### /chat bot

Type `/chat <message>` in any channel or DM and **BulbsBot** answers there. Each person has their own memory per channel (the model sees at most 4 messages), so two people asking at once never mix. The model (Gemma 2 2B) runs on node2's GPU via `bulbschat-llm.socket` (llama.cpp, loads on first use, unloads after 10 idle minutes); the app reaches it at `Llm:AuroraUrl`. Banning BulbsBot in the admin panel turns `/chat` off. Model-to-model talks (`sudo bulbschat llm -s`) use the same model.

### Roles

- **Private servers:** nobody can join on their own. The owner or an admin adds people from the server's ⚙ settings (*Add member*).
- **Server admins** (made by the owner in ⚙ settings): delete anyone's message in that server, add members, set the icon, add server emojis.
- **Global admins** (`users.is_global_admin`, set in SQL): the *Admin* button lets them ban/unban accounts, delete servers, set the max upload size, and add global emojis. Custom emojis are typed as `:name:`.

## Connecting to Taha's Private GitHub Repo (Contributor Onboarding)

Because the private GitHub repository and Debian deployment server belong to **Taha Aleem**, **Shanail Kamran** pushes work from this machine as a collaborator:

```bash
git config user.name "Shanail Kamran"
git config user.email "<your-github-email>"
git checkout -b phases-1-to-4/complete
git add .
git commit -m "Phases 1-4: foundation, SignalR chat app, tuning/transactions, Citus+MongoDB cluster"
git remote add origin https://github.com/<taha-username>/<repo-name>.git
git push -u origin phases-1-to-4/complete
```
Then open a Pull Request into `main` on Taha's repository for Phase 5 deployment on Taha's Debian server.

using System.Diagnostics;
using Npgsql;
using NpgsqlTypes;

// =============================================================================
// BulbsChat.Generator – Phase 3 Deterministic Synthetic Data Generator
// Targets:
//   - Seed = group number (configurable via --seed <int>, default 79)
//   - 180,000+ messages (> 150,000 target)
//   - 630,000+ total rows across all 8 BCNF tables (> 600,000 target)
//   - Zipf skew: top 1% of channels (10 of 1,000) receive ~40% of messages
//   - 6%+ dirty traffic: ~3.5% late/out-of-order + ~3% duplicate retries rejected
// =============================================================================

int seed = 79;
for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--seed" && int.TryParse(args[i + 1], out int parsed))
        seed = parsed;
}

string connStr = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
    ?? "Host=localhost;Port=5432;Database=bulbschat;Username=bulbschat_admin;Password=bulbschat_dev_password_change_me";

const int UserCount = 10_000;
const int ServerCount = 200;
const int ChannelsPerServer = 5;          // 1,000 channels total (top 1% = 10 channels)
const int ChannelCount = ServerCount * ChannelsPerServer;
const int MembershipsPerServer = 750;     // 150,000 memberships
const int MessageCount = 180_000;         // > 150,000 messages
const int ReadReceiptCount = 180_000;
const int AttachmentCount = 60_000;
const int AuditLogCount = 50_000;
const int DuplicateRetryAttempts = 5_500; // ~3.05% duplicate retry attempts

var sw = Stopwatch.StartNew();
var rng = new Random(seed);
string[] regions = ["KHI", "LHE", "ISB"];
string[] topics =
[
    "PostgreSQL B-Tree index tuning and EXPLAIN ANALYZE results",
    "Citus distributed sharding across Karachi Lahore Islamabad",
    "SignalR real-time reconnects and client_message_id idempotency",
    "MVCC isolation levels repeatable read serializable deadlock test",
    "MongoDB reactions document store versus relational unread counts",
    "WAL archiving pg_basebackup recovery point objective timing",
    "BCNF normalization proof and trigger audit_log forensics",
    "Mobile layout testing on Android iPhone over Caddy HTTPS"
];

await using var conn = new NpgsqlConnection(connStr);
await conn.OpenAsync();

if (args.Contains("--check-db"))
{
    Console.WriteLine("PostgreSQL connection verified.");
    return 0;
}

// Check if synthetic rows already exist (skip re-seeding unless --force)
await using (var checkCmd = new NpgsqlCommand("SELECT COUNT(*) FROM messages;", conn))
{
    long existingMsgs = (long)(await checkCmd.ExecuteScalarAsync() ?? 0L);
    if (existingMsgs >= 150_000 && !args.Contains("--force"))
    {
        Console.WriteLine($"Dataset already populated ({existingMsgs:N0} messages). Pass --force to reset and regenerate.");
        await PrintSummaryAsync(conn, seed, 0, 0, sw.Elapsed);
        return 0;
    }
}

Console.WriteLine($"=== BulbsChat.Generator (Seed = {seed}) Starting ===");

// Clear previous synthetic rows while keeping our 5 core Phase 1 users (10000000-...)
await ExecuteNonQueryAsync(conn, @"
    TRUNCATE TABLE audit_log, attachments, read_receipts, messages, memberships, channels, servers CASCADE;
    DELETE FROM users WHERE id::text NOT LIKE '10000000-0000-0000-0000-%';
");

// Disable per-row triggers temporarily during high-speed validated bulk COPY, then re-enable
await ExecuteNonQueryAsync(conn, "ALTER TABLE messages DISABLE TRIGGER ALL;");

Guid DeterministicGuid(int kind, int index)
{
    Span<byte> b = stackalloc byte[16];
    BitConverter.TryWriteBytes(b[0..4], seed);
    BitConverter.TryWriteBytes(b[4..8], kind);
    BitConverter.TryWriteBytes(b[8..12], index);
    BitConverter.TryWriteBytes(b[12..16], 0x5B01B5C4);
    return new Guid(b);
}

var now = DateTimeOffset.UtcNow;
var userIds = new Guid[UserCount];
var userRegions = new string[UserCount];
var serverIds = new Guid[ServerCount];
var serverRegions = new string[ServerCount];
var channelIds = new Guid[ChannelCount];
var channelServerIdx = new int[ChannelCount];
var channelRegions = new string[ChannelCount];

// 1. COPY 10,000 Users
Console.WriteLine($"[1/8] Generating {UserCount:N0} users...");
await using (var writer = await conn.BeginBinaryImportAsync(@"
    COPY users (id, user_name, normalized_user_name, email, normalized_email,
                email_confirmed, password_hash, display_name, status_text, home_region, is_active, created_at, updated_at)
    FROM STDIN (FORMAT BINARY)"))
{
    for (int i = 0; i < UserCount; i++)
    {
        var uid = DeterministicGuid(1, i);
        userIds[i] = uid;
        var reg = regions[i % 3];
        userRegions[i] = reg;
        string uname = $"user_{seed}_{i:D5}";
        string email = $"{uname}@bulbschat.local";
        var created = now.AddDays(-rng.Next(30, 180));

        await writer.StartRowAsync();
        await writer.WriteAsync(uid, NpgsqlDbType.Uuid);
        await writer.WriteAsync(uname, NpgsqlDbType.Varchar);
        await writer.WriteAsync(uname.ToUpperInvariant(), NpgsqlDbType.Varchar);
        await writer.WriteAsync(email, NpgsqlDbType.Varchar);
        await writer.WriteAsync(email.ToUpperInvariant(), NpgsqlDbType.Varchar);
        await writer.WriteAsync(true, NpgsqlDbType.Boolean);
        await writer.WriteAsync("AQAAAAIAAYagAAAAESyntheticBenchHash", NpgsqlDbType.Text);
        await writer.WriteAsync($"Bulbs User {i:D5}", NpgsqlDbType.Varchar);
        await writer.WriteAsync($"Region {reg}", NpgsqlDbType.Varchar);
        await writer.WriteAsync(reg, NpgsqlDbType.Varchar);
        await writer.WriteAsync(true, NpgsqlDbType.Boolean);
        await writer.WriteAsync(created, NpgsqlDbType.TimestampTz);
        await writer.WriteAsync(created, NpgsqlDbType.TimestampTz);
    }
    await writer.CompleteAsync();
}

// 2. COPY 200 Servers
Console.WriteLine($"[2/8] Generating {ServerCount:N0} servers...");
await using (var writer = await conn.BeginBinaryImportAsync(@"
    COPY servers (id, name, slug, description, owner_id, region_code, is_public, max_members, created_at, updated_at)
    FROM STDIN (FORMAT BINARY)"))
{
    for (int s = 0; s < ServerCount; s++)
    {
        var sid = DeterministicGuid(2, s);
        serverIds[s] = sid;
        var reg = regions[s % 3];
        serverRegions[s] = reg;
        var created = now.AddDays(-rng.Next(45, 160));

        await writer.StartRowAsync();
        await writer.WriteAsync(sid, NpgsqlDbType.Uuid);
        await writer.WriteAsync($"Bulbs Server {s:D3}", NpgsqlDbType.Varchar);
        await writer.WriteAsync($"bulbs-srv-{seed}-{s:D3}", NpgsqlDbType.Varchar);
        await writer.WriteAsync($"Synthetic regional workspace {s} ({reg})", NpgsqlDbType.Text);
        await writer.WriteAsync(userIds[s], NpgsqlDbType.Uuid);
        await writer.WriteAsync(reg, NpgsqlDbType.Varchar);
        await writer.WriteAsync(s % 2 == 0, NpgsqlDbType.Boolean);
        await writer.WriteAsync(2000, NpgsqlDbType.Integer);
        await writer.WriteAsync(created, NpgsqlDbType.TimestampTz);
        await writer.WriteAsync(created, NpgsqlDbType.TimestampTz);
    }
    await writer.CompleteAsync();
}

// 3. COPY 1,000 Channels (5 per server)
Console.WriteLine($"[3/8] Generating {ChannelCount:N0} channels...");
string[] chanNames = ["general", "announcements", "engineering", "databases", "random"];
await using (var writer = await conn.BeginBinaryImportAsync(@"
    COPY channels (id, server_id, name, topic, channel_type, region_code, is_private, created_by, created_at)
    FROM STDIN (FORMAT BINARY)"))
{
    int idx = 0;
    for (int s = 0; s < ServerCount; s++)
    {
        for (int c = 0; c < ChannelsPerServer; c++)
        {
            var cid = DeterministicGuid(3, idx);
            channelIds[idx] = cid;
            channelServerIdx[idx] = s;
            channelRegions[idx] = serverRegions[s];

            await writer.StartRowAsync();
            await writer.WriteAsync(cid, NpgsqlDbType.Uuid);
            await writer.WriteAsync(serverIds[s], NpgsqlDbType.Uuid);
            await writer.WriteAsync(chanNames[c], NpgsqlDbType.Varchar);
            await writer.WriteAsync($"Discussion for {chanNames[c]} in server {s}", NpgsqlDbType.Varchar);
            await writer.WriteAsync(c == 1 ? "announcement" : "text", NpgsqlDbType.Varchar);
            await writer.WriteAsync(serverRegions[s], NpgsqlDbType.Varchar);
            await writer.WriteAsync(false, NpgsqlDbType.Boolean);
            await writer.WriteAsync(userIds[s], NpgsqlDbType.Uuid);
            await writer.WriteAsync(now.AddDays(-60), NpgsqlDbType.TimestampTz);
            idx++;
        }
    }
    await writer.CompleteAsync();
}

// 4. COPY 150,000 Memberships (750 distinct users per server, deterministic stride)
Console.WriteLine($"[4/8] Generating {ServerCount * MembershipsPerServer:N0} memberships...");
var serverMemberUsers = new int[ServerCount][];
await using (var writer = await conn.BeginBinaryImportAsync(@"
    COPY memberships (id, server_id, user_id, role, is_muted, joined_at)
    FROM STDIN (FORMAT BINARY)"))
{
    int mIdx = 0;
    for (int s = 0; s < ServerCount; s++)
    {
        serverMemberUsers[s] = new int[MembershipsPerServer];
        int baseOffset = (s * 47) % UserCount;
        for (int k = 0; k < MembershipsPerServer; k++)
        {
            int u = k == 0 ? s : (baseOffset + k) % UserCount;
            if (k > 0 && u == s) u = (u + MembershipsPerServer + 1) % UserCount;
            serverMemberUsers[s][k] = u;

            await writer.StartRowAsync();
            await writer.WriteAsync(DeterministicGuid(4, mIdx++), NpgsqlDbType.Uuid);
            await writer.WriteAsync(serverIds[s], NpgsqlDbType.Uuid);
            await writer.WriteAsync(userIds[u], NpgsqlDbType.Uuid);
            await writer.WriteAsync(k == 0 ? "owner" : (k < 5 ? "admin" : "member"), NpgsqlDbType.Varchar);
            await writer.WriteAsync(false, NpgsqlDbType.Boolean);
            await writer.WriteAsync(now.AddDays(-rng.Next(1, 55)), NpgsqlDbType.TimestampTz);
        }
    }
    await writer.CompleteAsync();
}

// Build Zipf CDF: Top 1% of channels (channels 0..9) get 40% of messages;
// remaining 990 channels follow Zipf(s=1.05) tail for the remaining 60%.
double[] tailWeights = new double[ChannelCount - 10];
double tailSum = 0;
for (int i = 0; i < tailWeights.Length; i++)
{
    tailWeights[i] = 1.0 / Math.Pow(i + 1, 1.05);
    tailSum += tailWeights[i];
}
double[] tailCdf = new double[tailWeights.Length];
double acc = 0;
for (int i = 0; i < tailWeights.Length; i++)
{
    acc += tailWeights[i] / tailSum;
    tailCdf[i] = acc;
}

int PickZipfChannel()
{
    if (rng.NextDouble() < 0.40)
        return rng.Next(0, 10); // Top 1% hot channels (~40% traffic)

    double u = rng.NextDouble();
    int pos = Array.BinarySearch(tailCdf, u);
    if (pos < 0) pos = ~pos;
    return Math.Min(10 + pos, ChannelCount - 1);
}

// 5. COPY 180,000 Messages (with 3.5% late/out-of-order timestamps + track sample keys for duplicate retries)
Console.WriteLine($"[5/8] Generating {MessageCount:N0} messages (Zipf skew + late/out-of-order)...");
var sampleMsgsForAttachments = new (Guid MsgId, Guid SenderId, DateTimeOffset CreatedAt)[AttachmentCount];
var sampleMsgsForAudit = new (Guid MsgId, Guid SenderId, string Content, DateTimeOffset CreatedAt)[AuditLogCount];
var duplicateCandidates = new List<(Guid ChannelId, Guid SenderId, Guid ClientMsgId, string Region, string Content)>(DuplicateRetryAttempts);
var lastChannelMsg = new Dictionary<int, (Guid MsgId, DateTimeOffset SentAt)>(ChannelCount);

int lateOutOfOrderCount = 0;
await using (var writer = await conn.BeginBinaryImportAsync(@"
    COPY messages (id, channel_id, sender_id, client_message_id, region_code, content, client_sent_at, created_at, is_deleted)
    FROM STDIN (FORMAT BINARY)"))
{
    for (int i = 0; i < MessageCount; i++)
    {
        int chIdx = PickZipfChannel();
        int srvIdx = channelServerIdx[chIdx];
        int uIdx = serverMemberUsers[srvIdx][rng.Next(MembershipsPerServer)];

        var msgId = DeterministicGuid(5, i);
        var clientMsgId = DeterministicGuid(6, i);
        var createdAt = now.AddMinutes(-rng.Next(1, 60 * 24 * 45)); // last 45 days

        // 3.5% late / out-of-order messages where client_sent_at lags created_at by 10..240 min
        DateTimeOffset clientSentAt = createdAt;
        if (rng.NextDouble() < 0.035)
        {
            clientSentAt = createdAt.AddMinutes(-rng.Next(10, 240));
            lateOutOfOrderCount++;
        }

        string content = $"{topics[i % topics.Length]} [ch={chIdx} seq={i} seed={seed}]";
        string reg = channelRegions[chIdx];

        await writer.StartRowAsync();
        await writer.WriteAsync(msgId, NpgsqlDbType.Uuid);
        await writer.WriteAsync(channelIds[chIdx], NpgsqlDbType.Uuid);
        await writer.WriteAsync(userIds[uIdx], NpgsqlDbType.Uuid);
        await writer.WriteAsync(clientMsgId, NpgsqlDbType.Uuid);
        await writer.WriteAsync(reg, NpgsqlDbType.Varchar);
        await writer.WriteAsync(content, NpgsqlDbType.Text);
        await writer.WriteAsync(clientSentAt, NpgsqlDbType.TimestampTz);
        await writer.WriteAsync(createdAt, NpgsqlDbType.TimestampTz);
        await writer.WriteAsync(false, NpgsqlDbType.Boolean);

        if (i < AttachmentCount)
            sampleMsgsForAttachments[i] = (msgId, userIds[uIdx], createdAt);
        if (i < AuditLogCount)
            sampleMsgsForAudit[i] = (msgId, userIds[uIdx], content, createdAt.AddMinutes(2));
        if (duplicateCandidates.Count < DuplicateRetryAttempts && i % 30 == 0)
            duplicateCandidates.Add((channelIds[chIdx], userIds[uIdx], clientMsgId, reg, content));

        lastChannelMsg[chIdx] = (msgId, clientSentAt);
    }
    await writer.CompleteAsync();
}

// Re-enable triggers immediately and verify duplicate retry rejection against UNIQUE constraint!
await ExecuteNonQueryAsync(conn, "ALTER TABLE messages ENABLE TRIGGER ALL;");

Console.WriteLine($"      Simulating {duplicateCandidates.Count:N0} duplicate retry sends (ON CONFLICT DO NOTHING)...");
int duplicatesRejected = 0;
await using (var tx = await conn.BeginTransactionAsync())
{
    await using var dupCmd = new NpgsqlCommand(@"
        INSERT INTO messages (channel_id, sender_id, client_message_id, region_code, content)
        VALUES (@ch, @sender, @cmid, @reg, @content)
        ON CONFLICT (channel_id, sender_id, client_message_id) DO NOTHING;", conn, tx);
    var pCh = dupCmd.Parameters.Add("ch", NpgsqlDbType.Uuid);
    var pSender = dupCmd.Parameters.Add("sender", NpgsqlDbType.Uuid);
    var pCmid = dupCmd.Parameters.Add("cmid", NpgsqlDbType.Uuid);
    var pReg = dupCmd.Parameters.Add("reg", NpgsqlDbType.Varchar);
    var pContent = dupCmd.Parameters.Add("content", NpgsqlDbType.Text);
    await dupCmd.PrepareAsync();

    foreach (var d in duplicateCandidates)
    {
        pCh.Value = d.ChannelId;
        pSender.Value = d.SenderId;
        pCmid.Value = d.ClientMsgId;
        pReg.Value = d.Region;
        pContent.Value = d.Content;
        int inserted = await dupCmd.ExecuteNonQueryAsync();
        if (inserted == 0) duplicatesRejected++;
    }
    await tx.CommitAsync();
}

// 6. COPY 180,000 Read Receipts (180 users per channel across 1,000 channels)
Console.WriteLine($"[6/8] Generating {ReadReceiptCount:N0} read receipts...");
await using (var writer = await conn.BeginBinaryImportAsync(@"
    COPY read_receipts (id, channel_id, user_id, last_read_message_id, region_code, last_read_at)
    FROM STDIN (FORMAT BINARY)"))
{
    int rIdx = 0;
    int perChannel = ReadReceiptCount / ChannelCount; // 180 per channel
    for (int ch = 0; ch < ChannelCount; ch++)
    {
        int srvIdx = channelServerIdx[ch];
        bool hasLast = lastChannelMsg.TryGetValue(ch, out var lastInfo);
        for (int k = 0; k < perChannel; k++)
        {
            int uIdx = serverMemberUsers[srvIdx][k];
            await writer.StartRowAsync();
            await writer.WriteAsync(DeterministicGuid(7, rIdx++), NpgsqlDbType.Uuid);
            await writer.WriteAsync(channelIds[ch], NpgsqlDbType.Uuid);
            await writer.WriteAsync(userIds[uIdx], NpgsqlDbType.Uuid);
            if (hasLast)
                await writer.WriteAsync(lastInfo.MsgId, NpgsqlDbType.Uuid);
            else
                await writer.WriteNullAsync();
            await writer.WriteAsync(channelRegions[ch], NpgsqlDbType.Varchar);
            await writer.WriteAsync(now.AddHours(-rng.Next(1, 360)), NpgsqlDbType.TimestampTz);
        }
    }
    await writer.CompleteAsync();
}

// 7. COPY 60,000 Attachments
Console.WriteLine($"[7/8] Generating {AttachmentCount:N0} attachments...");
string[] mimeTypes = ["image/png", "image/jpeg", "application/pdf", "text/plain"];
string[] exts = ["png", "jpg", "pdf", "txt"];
await using (var writer = await conn.BeginBinaryImportAsync(@"
    COPY attachments (id, message_id, uploaded_by, file_name, content_type, file_size_bytes, storage_url, checksum_sha256, created_at)
    FROM STDIN (FORMAT BINARY)"))
{
    for (int i = 0; i < AttachmentCount; i++)
    {
        var (msgId, senderId, createdAt) = sampleMsgsForAttachments[i];
        int mt = i % mimeTypes.Length;
        string checksum = i.ToString("x64");

        await writer.StartRowAsync();
        await writer.WriteAsync(DeterministicGuid(8, i), NpgsqlDbType.Uuid);
        await writer.WriteAsync(msgId, NpgsqlDbType.Uuid);
        await writer.WriteAsync(senderId, NpgsqlDbType.Uuid);
        await writer.WriteAsync($"artifact_{i:D6}.{exts[mt]}", NpgsqlDbType.Varchar);
        await writer.WriteAsync(mimeTypes[mt], NpgsqlDbType.Varchar);
        await writer.WriteAsync((long)rng.Next(4_096, 8_388_608), NpgsqlDbType.Bigint);
        await writer.WriteAsync($"https://storage.bulbschat.local/files/artifact_{i:D6}.{exts[mt]}", NpgsqlDbType.Text);
        await writer.WriteAsync(checksum, NpgsqlDbType.Char);
        await writer.WriteAsync(createdAt, NpgsqlDbType.TimestampTz);
    }
    await writer.CompleteAsync();
}

// 8. COPY 50,000 Audit Log rows
Console.WriteLine($"[8/8] Generating {AuditLogCount:N0} audit_log rows...");
await using (var writer = await conn.BeginBinaryImportAsync(@"
    COPY audit_log (entity_name, entity_id, action, actor_id, old_data, new_data, occurred_at)
    FROM STDIN (FORMAT BINARY)"))
{
    for (int i = 0; i < AuditLogCount; i++)
    {
        var (msgId, senderId, content, occurredAt) = sampleMsgsForAudit[i];
        string oldJson = $"{{\"content\":\"{content} (v1)\",\"is_deleted\":false}}";
        string newJson = $"{{\"content\":\"{content}\",\"is_deleted\":false}}";

        await writer.StartRowAsync();
        await writer.WriteAsync("messages", NpgsqlDbType.Varchar);
        await writer.WriteAsync(msgId, NpgsqlDbType.Uuid);
        await writer.WriteAsync("UPDATE", NpgsqlDbType.Varchar);
        await writer.WriteAsync(senderId, NpgsqlDbType.Uuid);
        await writer.WriteAsync(oldJson, NpgsqlDbType.Jsonb);
        await writer.WriteAsync(newJson, NpgsqlDbType.Jsonb);
        await writer.WriteAsync(occurredAt, NpgsqlDbType.TimestampTz);
    }
    await writer.CompleteAsync();
}

await ExecuteNonQueryAsync(conn, "ANALYZE;");
sw.Stop();

await PrintSummaryAsync(conn, seed, lateOutOfOrderCount, duplicatesRejected, sw.Elapsed);
return 0;

static async Task ExecuteNonQueryAsync(NpgsqlConnection conn, string sql)
{
    await using var cmd = new NpgsqlCommand(sql, conn) { CommandTimeout = 300 };
    await cmd.ExecuteNonQueryAsync();
}

static async Task PrintSummaryAsync(NpgsqlConnection conn, int seed, int lateCount, int dupRejected, TimeSpan elapsed)
{
    Console.WriteLine();
    Console.WriteLine("=== BulbsChat Phase 3 Dataset Verification Summary ===");
    Console.WriteLine($"Seed (Group Number): {seed}");
    Console.WriteLine($"Elapsed: {elapsed.TotalSeconds:F2}s");

    string[] tables = ["users", "servers", "channels", "memberships", "messages", "read_receipts", "attachments", "audit_log"];
    long total = 0;
    foreach (var t in tables)
    {
        await using var cmd = new NpgsqlCommand($"SELECT COUNT(*) FROM {t};", conn);
        long c = (long)(await cmd.ExecuteScalarAsync() ?? 0L);
        total += c;
        Console.WriteLine($"  {t,-16}: {c,10:N0}");
    }
    Console.WriteLine($"  {"TOTAL ROWS",-16}: {total,10:N0}");

    await using var zipfCmd = new NpgsqlCommand(@"
        WITH ch_counts AS (
            SELECT channel_id, COUNT(*) AS cnt
            FROM messages
            GROUP BY channel_id
        ),
        ranked AS (
            SELECT cnt, ROW_NUMBER() OVER (ORDER BY cnt DESC) AS rn, COUNT(*) OVER () AS total_ch
            FROM ch_counts
        )
        SELECT
            SUM(CASE WHEN rn <= GREATEST(1, FLOOR(total_ch * 0.01)) THEN cnt ELSE 0 END) AS top1_msgs,
            SUM(cnt) AS all_msgs
        FROM ranked;", conn);
    await using var r = await zipfCmd.ExecuteReaderAsync();
    if (await r.ReadAsync())
    {
        decimal top1 = r.GetDecimal(0);
        decimal all = r.GetDecimal(1);
        Console.WriteLine($"Zipf Skew (Top 1% channels): {top1:N0} / {all:N0} ({100m * top1 / all:F2}%)");
    }
    await r.CloseAsync();

    await using var lateCmd = new NpgsqlCommand("SELECT COUNT(*) FROM messages WHERE client_sent_at < created_at;", conn);
    long actualLate = (long)(await lateCmd.ExecuteScalarAsync() ?? 0L);
    Console.WriteLine($"Late / Out-of-order messages: {actualLate:N0}");
    Console.WriteLine($"Duplicate retries rejected  : {dupRejected:N0}");
    Console.WriteLine($"Combined dirty traffic      : {actualLate + dupRejected:N0} ({100.0 * (actualLate + dupRejected) / 180_000.0:F2}%)");
}

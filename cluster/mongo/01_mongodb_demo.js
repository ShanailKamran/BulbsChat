// =============================================================================
// BulbsChat – Phase 4: MongoDB Reactions & Attachment Metadata Demo
// Demonstrates: CRUD, 3 Queries, and Embed vs Reference Comparison
// =============================================================================

const db = db.getSiblingDB("bulbschat_nosql");

print("=== 1. RESET & SEED COLLECTIONS ===");
db.message_reactions.drop();
db.reaction_events.drop();
db.attachment_metadata.drop();

// --- CRUD Demo on message_reactions (Embedded model) ---
print("\n--- CRUD: CREATE (insertMany) ---");
const sampleMsgId = "50000000-0000-0000-0000-000000000001";
db.message_reactions.insertMany([
  {
    message_id: sampleMsgId,
    channel_id: "40000000-0000-0000-0000-000000000001",
    region_code: "KHI",
    reactions: [
      { emoji: "fire", count: 2, users: ["taha.aleem", "shanail.kamran"] },
      { emoji: "rocket", count: 1, users: ["ayesha.khan"] }
    ],
    total_reactions: 3,
    updated_at: new Date()
  },
  {
    message_id: "50000000-0000-0000-0000-000000000002",
    channel_id: "40000000-0000-0000-0000-000000000001",
    region_code: "KHI",
    reactions: [
      { emoji: "thumbs_up", count: 4, users: ["taha.aleem", "shanail.kamran", "ayesha.khan", "bilal.ahmed"] }
    ],
    total_reactions: 4,
    updated_at: new Date()
  }
]);

print("--- CRUD: READ (findOne) ---");
printjson(db.message_reactions.findOne({ message_id: sampleMsgId }));

print("--- CRUD: UPDATE ($addToSet + $inc reaction toggle) ---");
db.message_reactions.updateOne(
  { message_id: sampleMsgId, "reactions.emoji": "fire" },
  {
    $addToSet: { "reactions.$.users": "bilal.ahmed" },
    $inc: { "reactions.$.count": 1, total_reactions: 1 },
    $set: { updated_at: new Date() }
  }
);
printjson(db.message_reactions.findOne({ message_id: sampleMsgId }));

print("--- CRUD: DELETE (remove a temporary test reaction doc) ---");
db.message_reactions.insertOne({ message_id: "temp-delete-me", total_reactions: 0, reactions: [] });
const delRes = db.message_reactions.deleteOne({ message_id: "temp-delete-me" });
print("Deleted count:", delRes.deletedCount);

// --- Seed Rich Semi-Structured Attachment Metadata ---
const attDocs = [];
const codecs = ["h264", "vp9", "av1"];
for (let i = 1; i <= 500; i++) {
  const kind = i % 3 === 0 ? "video" : (i % 3 === 1 ? "image" : "pdf");
  const doc = {
    attachment_id: `att-${String(i).padStart(5, "0")}`,
    message_id: `msg-${String((i % 200) + 1).padStart(5, "0")}`,
    region_code: ["KHI", "LHE", "ISB"][i % 3],
    file_type: kind,
    size_bytes: 50000 + (i * 12345) % 15000000,
    virus_scan: { status: "clean", scanned_at: new Date() },
    tags: kind === "image" ? ["diagram", "ui"] : (kind === "video" ? ["demo", "viva"] : ["report", "adb"])
  };
  if (kind === "image") {
    doc.exif = { width: 1920, height: 1080, color_space: "sRGB", has_thumbnail: true };
  } else if (kind === "video") {
    doc.media = { duration_sec: 15 + (i % 120), codec: codecs[i % 3], resolution: "1080p" };
  } else {
    doc.document = { pages: 4 + (i % 20), text_extracted: true };
  }
  attDocs.push(doc);
}
db.attachment_metadata.insertMany(attDocs);
db.attachment_metadata.createIndex({ region_code: 1, file_type: 1, size_bytes: -1 });
db.attachment_metadata.createIndex({ tags: 1 });

// =============================================================================
// 2. EMBED VS REFERENCE BENCHMARK (10,000 REACTION EVENTS ON 200 MESSAGES)
// =============================================================================
print("\n=== 2. EMBED VS REFERENCE BENCHMARK (10,000 REACTIONS ACROSS 200 MESSAGES) ===");
const emojis = ["thumbs_up", "fire", "rocket", "heart", "eyes"];
const embedDocs = [];
const refEvents = [];

for (let m = 1; m <= 200; m++) {
  const msgId = `bench-msg-${String(m).padStart(4, "0")}`;
  const region = ["KHI", "LHE", "ISB"][m % 3];
  const reactionMap = {};
  for (let r = 0; r < 50; r++) {
    const emoji = emojis[(m + r) % emojis.length];
    const user = `user_${(r * 7 + m) % 500}`;
    if (!reactionMap[emoji]) reactionMap[emoji] = [];
    reactionMap[emoji].push(user);
    refEvents.push({
      message_id: msgId,
      region_code: region,
      emoji,
      user,
      created_at: new Date()
    });
  }
  const reactionsArr = Object.keys(reactionMap).map(e => ({
    emoji: e,
    count: reactionMap[e].length,
    users: reactionMap[e]
  }));
  embedDocs.push({
    message_id: msgId,
    region_code: region,
    reactions: reactionsArr,
    total_reactions: 50,
    updated_at: new Date()
  });
}

db.message_reactions.insertMany(embedDocs);
db.message_reactions.createIndex({ message_id: 1 });
db.reaction_events.insertMany(refEvents);
db.reaction_events.createIndex({ message_id: 1, emoji: 1 });

// Measure reading reactions for 50 messages (page of chat history)
const targetIds = [];
for (let m = 1; m <= 50; m++) targetIds.push(`bench-msg-${String(m).padStart(4, "0")}`);

const tEmbedStart = Date.now();
const embedResult = db.message_reactions.find({ message_id: { $in: targetIds } }).toArray();
const tEmbedMs = Date.now() - tEmbedStart;

const tRefStart = Date.now();
const refResult = db.reaction_events.aggregate([
  { $match: { message_id: { $in: targetIds } } },
  { $group: { _id: { message_id: "$message_id", emoji: "$emoji" }, count: { $sum: 1 }, users: { $push: "$user" } } },
  { $group: { _id: "$_id.message_id", reactions: { $push: { emoji: "$_id.emoji", count: "$count", users: "$users" } } } }
]).toArray();
const tRefMs = Date.now() - tRefStart;

print(`Embedded Model  (50-message chat page read): ${embedResult.length} docs in ${tEmbedMs} ms`);
print(`Referenced Model (50-message aggregation)  : ${refResult.length} docs in ${tRefMs} ms`);

// =============================================================================
// 3. THREE MONGODB QUERIES
// =============================================================================
print("\n=== 3. THREE MONGODB QUERIES ===");

print("--- Query 1: Top 5 Most-Reacted Messages by Emoji Breakdown ---");
printjson(db.message_reactions.aggregate([
  { $unwind: "$reactions" },
  { $group: { _id: "$reactions.emoji", total_clicks: { $sum: "$reactions.count" }, messages: { $sum: 1 } } },
  { $sort: { total_clicks: -1 } }
]).toArray());

print("--- Query 2: Regional Video Attachments by Codec & Average Size ---");
printjson(db.attachment_metadata.aggregate([
  { $match: { file_type: "video", "virus_scan.status": "clean" } },
  { $group: {
      _id: { region: "$region_code", codec: "$media.codec" },
      video_count: { $sum: 1 },
      avg_size_mb: { $avg: { $divide: ["$size_bytes", 1048576] } },
      avg_duration_sec: { $avg: "$media.duration_sec" }
  }},
  { $sort: { "_id.region": 1, video_count: -1 } }
]).toArray());

print("--- Query 3: Largest PDF/Image Artifacts Tagged 'adb' or 'diagram' (>= 5 MB) ---");
printjson(db.attachment_metadata.find(
  { tags: { $in: ["adb", "diagram"] }, size_bytes: { $gte: 5000000 } },
  { _id: 0, attachment_id: 1, region_code: 1, file_type: 1, size_bytes: 1, tags: 1 }
).sort({ size_bytes: -1 }).limit(5).toArray());

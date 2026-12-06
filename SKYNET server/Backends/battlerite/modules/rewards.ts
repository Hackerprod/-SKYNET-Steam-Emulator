// Items and files of an account: lootbox opening, reward lookups, quest sponsors, the game's cloud files. No game data is
// shipped: a chest pays a row of the small synthetic table in fixtures/config.json (chestRewards).
import { BackendRequest, crypto, store } from "../../framework/backend";
import { loadInventory } from "./accounts";
import { secured } from "./boot";
import { readConfig } from "./config";
import { errorReply, ok } from "./http";
import { addAmount, amountOf, bumpVersion, firstTime, modification } from "./inventory";
import { LOOTBOX_ID_MIN, MAX_STACK, MAX_FILE_CHARS, MAX_FILE_NAME_CHARS, MAX_FILES_PER_USER } from "./limits";
import { Config, DuplicateDustGain, FileDoc, PlayerStackableData } from "./types";
import { bodyObject, pick, safeId } from "./wire";

const MAX_LIST = 64;
// Items (emotes and the like) start here; owning one again pays DUPLICATE_DUST of the dust stackable instead.
const ITEM_ID_MIN = 500000;
const STACKABLE_DUST = 101;
const DUPLICATE_DUST = 50;

// What one opened chest pays: [shown stackable, amount shown, stackable paid, amount paid]. The fixed reward of the older
// settings wins when it is set; otherwise one row of the weighted table (the table may be empty: the chest then pays nothing).
function pickReward(config: Config): [number, number, number, number] | null {
    if (config.lootboxRewardType > 0 && config.lootboxRewardAmount > 0) {
        return [
            config.lootboxRewardType,
            config.lootboxRewardAmount,
            config.lootboxRewardType,
            config.lootboxRewardAmount
        ];
    }
    let total = 0;
    for (const row of config.chestRewards) {
        total += row.weight;
    }
    if (total <= 0) {
        return null;
    }
    const bytes = crypto.randomBytes(4);
    let roll = ((bytes[0] * 256 + bytes[1]) * 256 + bytes[2]) % total;
    for (const row of config.chestRewards) {
        if (roll < row.weight) {
            return [row.type, row.amount, row.currency > 0 ? row.currency : row.type, row.amount];
        }
        roll -= row.weight;
    }
    return null;
}

export const handleLootboxOpen = secured((req, session) => {
    const body = bodyObject(req);
    const type = body == null ? null : safeId(pick(body, "stackableId"));
    const modId = body == null ? undefined : pick(body, "modId");
    const inventory = loadInventory(session.userId);
    if (type == null || inventory == null || typeof modId !== "string" || (modId as string).length === 0) {
        return errorReply(400, "invalid request");
    }
    const refused = {
        success: false,
        newInventoryVersion: inventory.version,
        stackableModifications: [],
        duplicates: [],
        itemsReceived: []
    };
    // Only box-range stackables open; system state (legal terms, age) never does.
    if (type < LOOTBOX_ID_MIN || amountOf(inventory, type) <= 0) {
        return ok(refused);
    }
    const config = readConfig();
    const reward = pickReward(config);
    // A payout that would pass the stack cap is refused before anything is consumed (the request id is not spent either).
    const duplicate =
        reward != null && reward[2] === reward[0] && reward[0] >= ITEM_ID_MIN && amountOf(inventory, reward[0]) > 0;
    const paidType = reward == null ? 0 : duplicate ? STACKABLE_DUST : reward[2];
    const paidAmount = reward == null ? 0 : duplicate ? DUPLICATE_DUST : reward[3];
    if (reward != null && amountOf(inventory, paidType) + paidAmount > MAX_STACK) {
        return ok(refused);
    }
    if (!firstTime(inventory, modId as string)) {
        return ok(refused);
    }
    const mods: PlayerStackableData[] = [modification(type, -1)];
    const items: PlayerStackableData[] = [];
    const duplicates: DuplicateDustGain[] = [];
    addAmount(inventory, type, -1);
    if (reward != null) {
        items.push(modification(reward[0], reward[1]));
        // An item the account already owns pays dust instead (a currency or a shown currency drop is never a duplicate).
        if (duplicate) {
            duplicates.push({ stackableId: reward[0], dustGain: DUPLICATE_DUST });
            mods.push(modification(STACKABLE_DUST, DUPLICATE_DUST));
            addAmount(inventory, STACKABLE_DUST, DUPLICATE_DUST);
        } else {
            mods.push(modification(paidType, paidAmount));
            addAmount(inventory, paidType, paidAmount);
        }
    }
    const version = bumpVersion(inventory);
    store.put("inventory", String(session.userId), inventory);
    return ok({
        success: true,
        newInventoryVersion: version,
        stackableModifications: mods,
        duplicates: duplicates,
        itemsReceived: items
    });
});

// No reward is pending for any id.
export const handleRewardsGet = secured((req) => {
    const body = bodyObject(req);
    const raw = body == null ? undefined : pick(body, "rewardGuids");
    const rewards: unknown[] = [];
    if (Array.isArray(raw)) {
        for (const guid of raw as unknown[]) {
            if (typeof guid === "string" && (guid as string).length <= 64 && rewards.length < MAX_LIST) {
                rewards.push({ guid: guid, stackables: [] });
            }
        }
    }
    return ok({ rewards: rewards });
});

export const handleQuestRewardsGet = secured((req) => {
    const body = bodyObject(req);
    const raw = body == null ? undefined : pick(body, "questIds");
    const rewards: unknown[] = [];
    if (Array.isArray(raw)) {
        for (const item of raw as unknown[]) {
            const id = safeId(item);
            if (id != null && rewards.length < MAX_LIST) {
                rewards.push({ questId: id, rewardGuid: "", stackables: [], compensationStackables: [] });
            }
        }
    }
    return ok({ rewards: rewards });
});

// No quest sponsors exist: choosing or discarding one does nothing.
export const handleSetSponsor = secured(() => ok({ success: false, sponsorHistory: [] }));
export const handleDiscardSponsor = secured(() => ok({ success: false, sponsorHistory: [] }));
export const handleGroupAward = secured(() => ok({ success: false, stackableModifications: [] }));
export const handleLeagueRewards = secured((req) => {
    const body = bodyObject(req);
    const season = body == null ? null : safeId(pick(body, "seasonId"));
    const league = body == null ? null : safeId(pick(body, "leagueId"));
    return ok({ seasonID: season == null ? 0 : season, leagueID: league == null ? 0 : league, stackables: [] });
});
export const handleMatchReward = secured(() => errorReply(404, "no such match"));

// Cloud files of the game: at most MAX_FILES_PER_USER per account, file names of 1 to 64 safe characters.
function fileName(req: BackendRequest): string | null {
    const body = bodyObject(req);
    const name = body == null ? undefined : pick(body, "filename");
    if (typeof name !== "string") {
        return null;
    }
    const text = name as string;
    return text.length >= 1 && text.length <= MAX_FILE_NAME_CHARS && /^[A-Za-z0-9._-]+$/.test(text) ? text : null;
}

export const handleStorageSave = secured((req, session) => {
    const name = fileName(req);
    const body = bodyObject(req);
    const content = body == null ? undefined : pick(body, "content");
    if (name == null || typeof content !== "string" || (content as string).length > MAX_FILE_CHARS) {
        return errorReply(400, "invalid request");
    }
    const prefix = String(session.userId) + "/";
    const id = prefix + name;
    if (
        store.get("storage", id) == null &&
        store.list("storage", prefix, MAX_FILES_PER_USER + 1).length >= MAX_FILES_PER_USER
    ) {
        return errorReply(507, "storage full");
    }
    const doc: FileDoc = { content: content as string };
    store.put("storage", id, doc);
    return ok({});
});

export const handleStorageLoad = secured((req, session) => {
    const name = fileName(req);
    if (name == null) {
        return errorReply(400, "invalid request");
    }
    const doc: FileDoc | null = store.get("storage", String(session.userId) + "/" + name);
    return doc == null ? errorReply(404, "file not found") : ok({ filename: name, content: doc.content });
});

export const handleStorageDelete = secured((req, session) => {
    const name = fileName(req);
    if (name == null) {
        return errorReply(400, "invalid request");
    }
    store.delete("storage", String(session.userId) + "/" + name);
    return ok({});
});

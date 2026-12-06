// Wire documents (field names and types as the game's classes declare them) and the stored documents.

// Wire documents. Real success bodies carry only the payload fields (no status/code/message/property), and uint64 ids
// are JSON strings inside profile and inventory documents but numbers in the login answer and in requests.

// An error body: `code` repeats the HTTP status.
export interface ErrorBody {
    code: number;
    message: string;
}

export interface SessionResponse {
    sessionID: string;
    refreshToken: string;
    timeUntilExpire: number;
    userId: number;
}

export interface RefreshSessionResponse {
    refreshToken: string;
    timeUntilExpire: number;
    userId: number;
}

export interface GetCurrentGameVersionResponse {
    currentBloodgateVersion: number;
    currentGameplayVersion: number;
}

export interface AccountProfileData {
    userId: string;
    name: string;
    title: number;
    picture: number;
    displayFlags: number;
}

export interface PlayerStackableData {
    type: number;
    amount: number;
}

// An item the account already owned: shown as a duplicate that paid dust.
export interface DuplicateDustGain {
    stackableId: number;
    dustGain: number;
}

export interface PlayerQuestData {
    id: number;
    progress: number;
}

export interface InventoryData {
    userId: string;
    version: number;
    stackables: PlayerStackableData[];
}

export interface GetAccountResponse {
    profile: AccountProfileData;
    inventory: InventoryData;
    emailVerificationState: number;
    stackableChanges: unknown[];
    createTime: number;
}

export interface GetSteamInfoResponse {
    currency: string;
    country: string;
}

export interface GetGameDataInfoResponse {
    shopVersion: number;
}

// Stored documents (see the layout table in the plan: collection / id).

// accounts/<userId>
export interface AccountDoc {
    userId: number;
    name: string;
    title: number;
    picture: number;
    displayFlags: number;
    identity: string;
    createdAt: number;
    lastSeen: number;
    banned: boolean;
    // Where the name comes from: "skynet" (the SKYNET user's name, kept in step at login) or "user" (chosen in the game).
    // Absent on a default name and on accounts that predate the field.
    nameSource?: string;
}

// inventory/<userId>: wire InventoryData plus internal fields that never reach the wire.
export interface InventoryDoc {
    userId: number;
    version: number;
    stackables: PlayerStackableData[];
    quests: PlayerQuestData[];
    ops: string[];
    // The starter chest version this inventory was granted (absent: never).
    starter?: number;
}

export interface TokenEntry {
    h: string;
    exp: number;
}

// sess/<userId>
export interface SessionDoc {
    tokens: TokenEntry[];
    refresh: TokenEntry | null;
}

// tok/<h>
export interface TokenDoc {
    userId: number;
    exp: number;
}

// meta/counters
export interface CountersDoc {
    nextUserId: number;
    accounts: number;
    guests: number;
}

export interface GuestEntry {
    userId: number;
    lastSeen: number;
}

// meta/guestIndex
export interface GuestIndexDoc {
    entries: GuestEntry[];
}

// meta/guestRate: guest creations in the current window
export interface WindowDoc {
    windowStart: number;
    count: number;
}

export interface AddressWindow {
    ip: string;
    windowStart: number;
    count: number;
}

// ticketsSeen/<first hex digit>: hashes of the tickets logged in within the freshness window (bounded)
export interface SeenTicket {
    h: string;
    at: number;
}

export interface SeenTicketsDoc {
    entries: SeenTicket[];
}

// meta/fails
export interface FailsDoc {
    addresses: AddressWindow[];
}

export interface Config {
    bloodgateVersion: number;
    gameplayVersion: number;
    maxAccounts: number;
    maxGuests: number;
    guestIdleDays: number;
    newGuestsPer5Min: number;
    failedLoginsPer5Min: number;
    sessionSeconds: number;
    refreshSeconds: number;
    ticketMaxAgeSeconds: number;
    ticketReplayCheck: boolean;
    defaultTitle: number;
    defaultPicture: number;
    defaultDisplayFlags: number;
    country: string;
    currency: string;
    shopVersion: number;
    announcement: string;
    legalTermsAcceptedByDefault: boolean;
    lootboxRewardType: number;
    lootboxRewardAmount: number;
    starterVersion: number;
    starterChests: ChestStack[];
    chestRewards: ChestReward[];
    maxLobbies: number;
    lobbySeconds: number;
    chatSessionSeconds: number;
    maxChatSessions: number;
    maxChatRooms: number;
}

// A chest stack granted once per starter version (type is a stackable id of the lootbox range).
export interface ChestStack {
    type: number;
    amount: number;
}

// One row of the chest reward table. `type` is what the chest screen shows and `amount` how many; `currency` > 0 is the stackable
// that actually receives the amount (a currency drop is shown as its own id but pays coins); 0 grants `type` itself.
export interface ChestReward {
    type: number;
    amount: number;
    weight: number;
    currency: number;
}

// teams/<teamId>
export interface TeamDoc {
    teamID: number;
    members: number[];
    name: string;
    avatar: number;
    season: number;
    version: number;
    creator: number;
}

// teamsOf/<userId>: ids of the teams a user belongs to; teamKey/<sorted member ids joined by ","> -> { teamID }
export interface TeamsOfDoc {
    ids: number[];
}

// follows/<userId>: ids the user follows; followers/<userId>: ids that follow the user
export interface IdListDoc {
    ids: number[];
}

// storage/<userId>/<filename>
export interface FileDoc {
    content: string;
}

// chat/<sid>: one BOSH connection of an account. `queue` holds stanzas (XML text) waiting for its next request.
export interface ChatSessionDoc {
    sid: string;
    userId: number;
    authed: boolean;
    bound: boolean;
    resource: string;
    rid: number;
    lastSeen: number;
    queue: string[];
    queueBytes: number;
    rooms: string[];
    // The answer to request `last.rid`, sent again when the client repeats that request.
    last: { rid: number; body: string } | null;
    // Requests that arrived ahead of an earlier one (BOSH allows two in flight): processed in request id order.
    held?: { rid: number; text: string }[];
}

export interface RoomOccupant {
    userId: number;
    affiliation: string;
    role: string;
}

// rooms/<name>: a group chat room (a private lobby). `subject` is the text the room's leader published.
export interface RoomDoc {
    name: string;
    subject: string;
    occupants: RoomOccupant[];
}

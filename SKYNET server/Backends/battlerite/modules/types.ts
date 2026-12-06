// Wire documents (field names and types as the game's classes declare them) and the stored documents.

export interface BaseResponseFields {
    status: number;
    code: number;
    message: string;
    property: string;
}

export interface SteamAuthResponse extends BaseResponseFields {
    sessionID: string;
    refreshToken: string;
    timeUntilExpire: number;
    userID: number;
    position: number;
}

export interface RefreshSessionResponse extends BaseResponseFields {
    refreshToken: string;
    timeUntilExpire: number;
    userID: number;
}

export interface GetCurrentGameVersionResponse extends BaseResponseFields {
    currentBloodgateVersion: number;
    currentGameplayVersion: number;
    currentNexonVersion: number | null;
    skipVersionCheck: boolean;
}

export interface AccountProfileData {
    userId: number;
    name: string;
    title: number;
    picture: number;
    displayFlags: number;
}

export interface PlayerStackableData {
    type: number;
    amount: number;
}

export interface PlayerQuestData {
    id: number;
    progress: number;
}

export interface InventoryData {
    userId: number;
    version: number;
    stackables: PlayerStackableData[];
    quests: PlayerQuestData[];
}

export interface StackableChangeEntry {
    tag: number | null;
    type: number;
    amount: number;
}

export interface StackableChangeData {
    type: number;
    stackables: StackableChangeEntry[];
}

export interface GetAccountResponse extends BaseResponseFields {
    profile: AccountProfileData;
    inventory: InventoryData;
    newQuests: number[];
    emailVerificationState: number;
    stackableChanges: StackableChangeData[];
    createTime: number;
    hasDoneAccountTransfer: boolean;
}

export interface GetSteamInfoResponse extends BaseResponseFields {
    currency: string;
    country: string;
}

export interface GetGameDataInfoResponse extends BaseResponseFields {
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
}

// inventory/<userId>: wire InventoryData plus internal fields that never reach the wire.
export interface InventoryDoc {
    userId: number;
    version: number;
    stackables: PlayerStackableData[];
    quests: PlayerQuestData[];
    ops: string[];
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

// meta/fails
export interface FailsDoc {
    addresses: AddressWindow[];
}

export interface Config {
    bloodgateVersion: number;
    gameplayVersion: number;
    skipVersionCheck: boolean;
    maxAccounts: number;
    maxGuests: number;
    guestIdleDays: number;
    newGuestsPer5Min: number;
    failedLoginsPer5Min: number;
    sessionSeconds: number;
    refreshSeconds: number;
    defaultTitle: number;
    defaultPicture: number;
    defaultDisplayFlags: number;
    country: string;
    currency: string;
    shopVersion: number;
    announcement: string;
}

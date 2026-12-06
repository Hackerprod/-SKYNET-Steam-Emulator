// Fixed caps of the module. Operator-tunable values live in fixtures/config.json (see config.ts), these do not.

// Request bodies (encoded and decoded).
export const MAX_BODY_BYTES = 256 * 1024;
// A Steam ticket key (base64 text) is a shape check only: 16 bytes to 64 KiB of ticket.
export const MIN_KEY_BYTES = 16;
export const MAX_KEY_BYTES = 64 * 1024;
export const MAX_KEY_CHARS = 87384;
// Session and refresh secrets are 32 hex characters; anything longer is refused before hashing.
export const MAX_SECRET_CHARS = 128;
// Bearer sessions kept per user; the oldest one is dropped by the next login.
export const MAX_TOKENS_PER_USER = 4;
// Failed-login window (milliseconds) and the number of client addresses remembered by it.
export const FAIL_WINDOW_MS = 5 * 60 * 1000;
export const MAX_TRACKED_ADDRESSES = 256;
// Guest creation window (milliseconds).
export const GUEST_WINDOW_MS = 5 * 60 * 1000;
// The Steam app this module serves (backend.json appIds); the ticket must be for it.
export const APP_ID = 504370;
// Tickets remembered for the replay check, and how far ahead of the module clock an issue time may lie (seconds).
// (4096 ids, kept in 16 documents of 256 so a login reads and writes one small document).
export const MAX_SEEN_TICKETS = 4096;
export const SEEN_SHARDS = 16;
export const TICKET_FUTURE_SKEW_SECONDS = 60;
// First user id handed out.
export const FIRST_USER_ID = 1000;
// Largest user id that is handled as a JSON number (2^53 - 1).
export const MAX_SAFE_ID = 9007199254740991;
// RealTimeMessaging caps.
export const MAX_TOPIC_BYTES = 256;
export const MAX_SUBSCRIPTIONS_PER_CONNECTION = 64;
export const MAX_FRAME_BYTES = 4096;
// Stackables that carry the legal state of an account: the terms and privacy policy count as accepted when 203 holds
// exactly 1, the age check is done when 204 is owned.
export const STACKABLE_LEGAL_ACCEPTED = 203;
export const STACKABLE_AGE_VERIFIED = 204;
// Idempotency keys (request modIds) remembered per inventory.
export const MAX_OPS = 64;
// Names (account and team), stored files and social lists.
export const MIN_NAME_CHARS = 3;
export const MAX_NAME_CHARS = 20;
export const MAX_FILES_PER_USER = 16;
export const MAX_FILE_NAME_CHARS = 64;
export const MAX_FILE_CHARS = 32768;
export const MAX_FOLLOWS = 200;
// Followers of one account (above the following cap of any single account, so a few strangers cannot fill it).
export const MAX_FOLLOWERS = 1000;
// Stackable ids from here up are lootboxes and consumables (the range seen on real accounts); lower ids are
// system state (legal terms, age) and never openable.
export const LOOTBOX_ID_MIN = 400000;
// Largest amount of one stackable an account can hold through rewards of this module.
export const MAX_STACK = 1000000;
export const MAX_TEAMS_PER_USER = 8;
export const MAX_TEAM_MEMBERS = 3;
export const FIRST_TEAM_ID = 1000;
export const MAX_LEADERBOARD_ROWS = 100;
// Teams read to build one leaderboard answer.
export const MAX_LEADERBOARD_TEAMS = 1000;
// Chests: stackable ids of the lootbox range, the reward table and the starter list are bounded.
export const LOOTBOX_ID_MAX = 401000;
export const MAX_CHEST_ROWS = 16;
export const MAX_CHEST_AMOUNT = 100000;
export const MAX_STARTER_AMOUNT = 100;
// Public lobbies (REST): rows, list sizes and text lengths of one lobby document.
export const MAX_LOBBY_PLAYERS = 16;
export const MAX_LOBBY_OBSERVERS = 16;
export const MAX_LOBBY_ID_CHARS = 128;
export const MAX_LOBBY_TEXT_CHARS = 64;
// Chat (BOSH/XMPP): one connection per account, frames and stanzas are small, queues and rooms are bounded.
export const MAX_CHAT_BODY_BYTES = 64 * 1024;
export const MAX_CHAT_STANZAS_PER_REQUEST = 32;
export const MAX_CHAT_QUEUE = 128;
export const MAX_CHAT_QUEUE_BYTES = 128 * 1024;
export const MAX_ROOM_OCCUPANTS = 16;
export const MAX_ROOMS_PER_USER = 2;
export const MAX_ROOM_SUBJECT_CHARS = 8192;
export const MAX_ROOM_MESSAGE_CHARS = 8192;
export const MAX_ROOM_NAME_CHARS = 64;
// New chat connections per client address in one failure window, and how long a connection may stay without its login.
export const MAX_CHAT_NEW_PER_WINDOW = 60;
export const CHAT_UNAUTH_SECONDS = 20;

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

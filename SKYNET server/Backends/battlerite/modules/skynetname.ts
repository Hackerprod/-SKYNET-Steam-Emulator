// The account name follows the SKYNET user that owns the verified Steam id, until the player picks a name in the game.
// The host gives the name only; it is shortened to the game's name rules and made unique here. Guest accounts have no
// SKYNET user and keep their default name.
import { steam, store } from "../../framework/backend";
import { loadAccount } from "./accounts";
import { isGuestIdentity } from "./identity";
import { MAX_NAME_CHARS, MIN_NAME_CHARS } from "./limits";
import { AccountDoc } from "./types";

const DEFAULT_NAME = /^(player|guest)[0-9]+$/i;

// The default names of accounts ("Player1000", "Guest1000") are reserved so a name never collides with one.
export function reservedName(name: string): boolean {
    return DEFAULT_NAME.test(name);
}

export function validName(name: string): boolean {
    return (
        name.length >= MIN_NAME_CHARS &&
        name.length <= MAX_NAME_CHARS &&
        name === name.trim() &&
        /^[A-Za-z0-9 ._-]+$/.test(name)
    );
}

// A SKYNET display name in the game's name alphabet: other characters become "_", at most MAX_NAME_CHARS, no edge spaces.
// Null when nothing usable is left.
export function cleanName(raw: string): string | null {
    let out = "";
    for (let i = 0; i < raw.length && out.length < MAX_NAME_CHARS * 2; i++) {
        const c = raw.charAt(i);
        out += /^[A-Za-z0-9 ._-]$/.test(c) ? c : "_";
    }
    out = out.substring(0, MAX_NAME_CHARS).trim();
    return validName(out) && !/^_+$/.test(out) ? out : null;
}

export function nameOwner(name: string): number | null {
    const row: { userId: number } | null = store.get("names", name.toLowerCase());
    return row == null ? null : row.userId;
}

// The wanted name when it is free; otherwise the wanted name with "_<userId>" (and "_<n>" when even that is taken), always
// within MAX_NAME_CHARS and never reserved or owned by another account. Null when no free name is found.
function uniqueFor(wanted: string, userId: number): string | null {
    const free = (name: string): boolean => {
        const owner = nameOwner(name);
        return !reservedName(name) && (owner == null || owner === userId);
    };
    if (free(wanted)) {
        return wanted;
    }
    for (let n = 0; n < 6; n++) {
        const suffix = "_" + String(userId) + (n === 0 ? "" : "_" + String(n));
        const candidate = wanted.substring(0, Math.max(0, MAX_NAME_CHARS - suffix.length)).trim() + suffix;
        if (validName(candidate) && free(candidate)) {
            return candidate;
        }
    }
    return null;
}

// Brings the account name to the SKYNET user's name when the account name is still the default or came from SKYNET.
// A name chosen in the game ("user") is never touched. Returns true when the stored name changed.
export function syncSkynetName(userId: number, identity: string): boolean {
    if (isGuestIdentity(identity) || !identity.startsWith("steam:")) {
        return false;
    }
    const account = loadAccount(userId);
    if (account == null) {
        return false;
    }
    const source = account.nameSource;
    if (source === "user" || (source === undefined && !reservedName(account.name))) {
        return false;
    }
    const raw = steam.userName(identity.substring("steam:".length));
    const cleaned = raw == null ? null : cleanName(raw);
    if (cleaned == null) {
        return false;
    }
    const wanted = uniqueFor(cleaned, userId);
    if (wanted == null) {
        return false;
    }
    if (wanted === account.name && source === "skynet") {
        return false;
    }
    adopt(account, wanted);
    return true;
}

function adopt(account: AccountDoc, name: string): void {
    const old = account.name.toLowerCase();
    if (old !== name.toLowerCase() && nameOwner(account.name) === account.userId) {
        store.delete("names", old);
    }
    store.put("names", name.toLowerCase(), { userId: account.userId });
    account.name = name;
    account.nameSource = "skynet";
    store.put("accounts", String(account.userId), account);
}

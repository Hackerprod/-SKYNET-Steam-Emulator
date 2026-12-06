// Stackable arithmetic on a stored inventory. Every change bumps the inventory version once; the client applies the
// returned modifications as DELTAS on top of its copy and expects the new version.
import { crypto, enc } from "../../framework/backend";
import { MAX_OPS, MAX_STACK, STACKABLE_AGE_VERIFIED, STACKABLE_LEGAL_ACCEPTED } from "./limits";
import { Config, InventoryDoc, PlayerStackableData } from "./types";

export function amountOf(inventory: InventoryDoc, type: number): number {
    for (const s of inventory.stackables) {
        if (s.type === type) {
            return s.amount;
        }
    }
    return 0;
}

// Sets the amount of a stackable (created when absent). Returns true when the stored value changed.
export function setAmount(inventory: InventoryDoc, type: number, amount: number): boolean {
    for (const s of inventory.stackables) {
        if (s.type === type) {
            if (s.amount === amount) {
                return false;
            }
            s.amount = amount;
            return true;
        }
    }
    inventory.stackables.push({ type: type, amount: amount });
    return true;
}

export function addAmount(inventory: InventoryDoc, type: number, delta: number): void {
    setAmount(inventory, type, amountOf(inventory, type) + delta);
}

export function bumpVersion(inventory: InventoryDoc): number {
    inventory.version = inventory.version + 1;
    return inventory.version;
}

// True the first time a request id is seen; it is remembered (the last MAX_OPS only). An id over 64 characters is
// remembered by its SHA-256. Callers refuse an empty id before asking.
export function firstTime(inventory: InventoryDoc, modId: string): boolean {
    const key = modId.length > 64 ? enc.hex(crypto.sha256(enc.utf8(modId))) : modId;
    if (inventory.ops.indexOf(key) >= 0) {
        return false;
    }
    inventory.ops.push(key);
    while (inventory.ops.length > MAX_OPS) {
        inventory.ops.shift();
    }
    return true;
}

// The legal state of an account: terms and privacy accepted, age verified. Returns true when the inventory changed.
export function grantLegal(inventory: InventoryDoc): boolean {
    const a = setAmount(inventory, STACKABLE_LEGAL_ACCEPTED, 1);
    const b = amountOf(inventory, STACKABLE_AGE_VERIFIED) > 0 ? false : setAmount(inventory, STACKABLE_AGE_VERIFIED, 1);
    if (a || b) {
        bumpVersion(inventory);
        return true;
    }
    return false;
}

// The starter chests of the configured version, granted once per inventory (a later version grants its list again).
// Returns true when the inventory changed.
export function grantStarter(inventory: InventoryDoc, config: Config): boolean {
    if (
        config.starterChests.length === 0 ||
        (inventory.starter !== undefined && inventory.starter >= config.starterVersion)
    ) {
        return false;
    }
    for (const stack of config.starterChests) {
        setAmount(inventory, stack.type, Math.min(MAX_STACK, amountOf(inventory, stack.type) + stack.amount));
    }
    inventory.starter = config.starterVersion;
    bumpVersion(inventory);
    return true;
}

export function modification(type: number, amount: number): PlayerStackableData {
    return { type: type, amount: amount };
}

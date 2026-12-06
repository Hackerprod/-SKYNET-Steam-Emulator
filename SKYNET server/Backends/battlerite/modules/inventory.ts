// Stackable arithmetic on a stored inventory. Every change bumps the inventory version once; the client applies the
// returned modifications as DELTAS on top of its copy and expects the new version.
import { MAX_OPS, STACKABLE_AGE_VERIFIED, STACKABLE_LEGAL_ACCEPTED } from "./limits";
import { InventoryDoc, PlayerStackableData } from "./types";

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

// True the first time a request id is seen; it is remembered (the last MAX_OPS only). An empty id is never remembered.
export function firstTime(inventory: InventoryDoc, modId: string): boolean {
    if (modId.length === 0 || modId.length > 64) {
        return true;
    }
    if (inventory.ops.indexOf(modId) >= 0) {
        return false;
    }
    inventory.ops.push(modId);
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

export function modification(type: number, amount: number): PlayerStackableData {
    return { type: type, amount: amount };
}

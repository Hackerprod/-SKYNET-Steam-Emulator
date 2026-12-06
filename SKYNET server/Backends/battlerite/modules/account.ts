// account/* routes of the boot flow. All of them need a live bearer session.
import { BackendRequest, BackendResponse, store, time } from "../../framework/backend";
import { loadInventory } from "./accounts";
import { grantLegal, grantStarter } from "./inventory";
import { readConfig } from "./config";
import { authed } from "./sessions";
import { errorReply, ok, unauthorized } from "./http";
import { toWireAccount, toWireGameDataInfo, toWireSteamInfo } from "./wire";

export function handleAccount(req: BackendRequest): BackendResponse {
    const session = authed(req, time.nowMs());
    if (session == null) {
        return unauthorized();
    }
    const inventory = loadInventory(session.userId);
    if (inventory == null) {
        return errorReply(404, "account data missing");
    }
    // An account that predates the setting (or was created without it) is brought to the accepted state on its next read.
    const config = readConfig();
    const legal = config.legalTermsAcceptedByDefault && grantLegal(inventory);
    const starter = grantStarter(inventory, config);
    if (legal || starter) {
        store.put("inventory", String(session.userId), inventory);
    }
    return ok(toWireAccount(session.account, inventory));
}

export function handleSteamInfo(req: BackendRequest): BackendResponse {
    if (authed(req, time.nowMs()) == null) {
        return unauthorized();
    }
    return ok(toWireSteamInfo(readConfig()));
}

export function handleGameDataInfo(req: BackendRequest): BackendResponse {
    if (authed(req, time.nowMs()) == null) {
        return unauthorized();
    }
    return ok(toWireGameDataInfo(readConfig()));
}

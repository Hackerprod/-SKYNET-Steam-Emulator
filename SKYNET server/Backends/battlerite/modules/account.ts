// account/* routes of the boot flow. All of them need a live bearer session.
import { BackendRequest, BackendResponse, res, time } from "../../framework/backend";
import { loadInventory } from "./accounts";
import { readConfig } from "./config";
import { authed } from "./sessions";
import { errorReply, toWireAccount, toWireGameDataInfo, toWireSteamInfo } from "./wire";

export function handleAccount(req: BackendRequest): BackendResponse {
    const session = authed(req, time.nowMs());
    if (session == null) {
        return errorReply(401, 9, "not logged in");
    }
    const inventory = loadInventory(session.userId);
    if (inventory == null) {
        return errorReply(404, 10, "account data missing");
    }
    return res.json(toWireAccount(session.account, inventory));
}

export function handleSteamInfo(req: BackendRequest): BackendResponse {
    if (authed(req, time.nowMs()) == null) {
        return errorReply(401, 9, "not logged in");
    }
    return res.json(toWireSteamInfo(readConfig()));
}

export function handleGameDataInfo(req: BackendRequest): BackendResponse {
    if (authed(req, time.nowMs()) == null) {
        return errorReply(401, 9, "not logged in");
    }
    return res.json(toWireGameDataInfo(readConfig()));
}

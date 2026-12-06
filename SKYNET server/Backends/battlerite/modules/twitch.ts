// Twitch integration: no account is ever linked and no stream is listed.
import { loadAccount } from "./accounts";
import { secured } from "./boot";
import { ok } from "./http";
import { anyId } from "./social";
import { bodyObject, pick } from "./wire";

// Users without a linked account are listed by id only.
export const handleTwitchUsers = secured((req) => {
    const body = bodyObject(req);
    const raw = body == null ? undefined : pick(body, "userIds");
    const users: { userId: string }[] = [];
    if (Array.isArray(raw)) {
        for (const item of raw as unknown[]) {
            const id = anyId(item);
            if (id != null && users.length < 64 && loadAccount(id) != null) {
                users.push({ userId: String(id) });
            }
        }
    }
    return ok({ users: users });
});

export const handleTwitchGoods = secured(() => ok({ goodsReceived: [], stackableUpdates: [] }));

// The older read of the same data: nobody has a linked name.
export const handleTwitchUserData = secured(() => ok({ users: [] }));

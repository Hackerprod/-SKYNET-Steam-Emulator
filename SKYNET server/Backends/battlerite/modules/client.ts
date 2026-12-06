// Headers the game sends on every API call: `Client-Version: Bloodgate=<n>,Gameplay=<n>` and `GameId: <n>`.
// They are read leniently (a missing or odd value is null) and never decide access.
import { BackendRequest } from "../../framework/backend";

export interface ClientVersion {
    bloodgate: number;
    gameplay: number;
}

const VERSION_SHAPE = /^Bloodgate=([0-9]{1,6}),Gameplay=([0-9]{1,6})$/;
const GAME_ID_SHAPE = /^[0-9]{1,9}$/;

export function clientVersionOf(req: BackendRequest): ClientVersion | null {
    const text = req.header("Client-Version");
    if (text == null) {
        return null;
    }
    const m = VERSION_SHAPE.exec(text);
    return m == null ? null : { bloodgate: Number(m[1]), gameplay: Number(m[2]) };
}

export function gameIdOf(req: BackendRequest): number | null {
    const text = req.header("GameId");
    return text != null && GAME_ID_SHAPE.test(text) ? Number(text) : null;
}

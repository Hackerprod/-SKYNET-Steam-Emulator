// Matchmaking and sessions. No game server exists here, so a queue never finds a match: the status update tells the
// game that no server is available in the region (it ends the queue and shows its own message). Tickets are random
// opaque strings; nothing is kept for them.
import { crypto, enc } from "../../framework/backend";
import { secured } from "./boot";
import { errorReply, ok, okStream } from "./http";
import { bodyObject, pick } from "./wire";

function token(): string {
    return enc.base64(crypto.randomBytes(48));
}

export const handleMatchmakingTicket = secured(() => ok({ matchmakingTicket: token(), playMatchTicket: token() }));

export const handleQueue = secured((req) => {
    const body = bodyObject(req);
    const waited = body == null ? undefined : pick(body, "timeInQueue");
    const seconds =
        typeof waited === "number" && (waited as number) >= 0 && (waited as number) < 86400
            ? Math.floor(waited as number)
            : 0;
    return okStream([{ timeInQueue: seconds, regionAvailable: false }]);
});

export const handleCreateSession = secured(() => errorReply(503, "no game server is available"));

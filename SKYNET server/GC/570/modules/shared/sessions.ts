import { RawMessageContext } from "../../framework/gc";
import { GCConnectionStatus, Msg, Proto } from "../../generated/dota";

// GC sessions opened by a ClientHello since this server process started. A client keeps its own copy of the
// shared objects (lobby, party, ...) for as long as it believes it has a GC session; when the server restarts that
// state is gone here but not in the client, and the client then waits for objects to be destroyed that the server no
// longer knows. Telling the client it has no session makes it drop that state and say hello again.
const openSessions = new Set<bigint>();

export function openSession(steamId: bigint): void {
    openSessions.add(steamId);
}

/**
 * True when this player has an open session. Otherwise the player is told it has no GC session (the GC answer to a
 * request from a user it does not know) and false is returned: the caller must not act on the request.
 */
export function requireSession(ctx: RawMessageContext): boolean {
    if (openSessions.has(ctx.steamId)) {
        return true;
    }

    ctx.send(Msg.GCClientConnectionStatus, Proto.CMsgConnectionStatus, {
        status: GCConnectionStatus.NoSession,
        clientSessionNeed: 0
    });
    return false;
}

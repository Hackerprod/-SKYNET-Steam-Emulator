// Who is logging in. TEMPORARY guest rule until the Steam ticket decoder exists: one account per client address,
// reused across launches. The resolver is one function so the Steam identity can replace it and tests can inject one.
import { BackendRequest } from "../../framework/backend";

// Returns a stable identity string ("guest:<address>", later "steam:<id>") or null when the request has none.
export type IdentityResolver = (req: BackendRequest) => string | null;

const ADDRESS_CHARS = /^[0-9A-Fa-f:.%]{1,64}$/;

export function guestIdentity(req: BackendRequest): string | null {
    const ip = req.clientIp;
    if (ip == null || !ADDRESS_CHARS.test(ip)) {
        return null;
    }
    return "guest:" + ip;
}

let resolver: IdentityResolver = guestIdentity;

export function identityOf(req: BackendRequest): string | null {
    return resolver(req);
}

// Test seam (and the place the Steam resolver plugs in later).
export function setIdentityResolver(next: IdentityResolver): void {
    resolver = next;
}

export function isGuestIdentity(identity: string): boolean {
    return identity.startsWith("guest:");
}

// The address a failed login is counted against.
export function addressOf(req: BackendRequest): string {
    const ip = req.clientIp;
    return ip != null && ADDRESS_CHARS.test(ip) ? ip : "unknown";
}

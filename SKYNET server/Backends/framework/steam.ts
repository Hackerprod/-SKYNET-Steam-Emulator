// Steam identity helpers over the host. The ticket key never reaches the module: the host decodes the ticket.

export interface SteamTicket {
    // SteamID64 as decimal text. It is never a number: ids above 2^53 would lose digits.
    steamId: string;
    appId: number;
    // Unix seconds
    issuedAt: number;
    validUntil: number;
}

export const steam = {
    // true when the module's manifest sets encryptedAppTickets and the server holds a key for one of its apps.
    ticketsEnabled: (): boolean => beSteamTicketsEnabled(),
    // The owner of a base64 encrypted app ticket for one of the module's apps, or null for anything invalid, expired,
    // of another app or when the module did not opt in. Never throws on bad input.
    decodeTicket: (appId: number, ticketBase64: string): SteamTicket | null => beSteamTicket(appId, ticketBase64)
};

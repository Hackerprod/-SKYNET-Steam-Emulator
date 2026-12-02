// Optional chains short-circuit the whole chain: once a `?.` meets null or undefined the rest of the chain (member
// reads, calls, their arguments, indexes) is not evaluated and the result is undefined. A null that the chain reads
// itself stays null. Locks the forms the Game Coordinator scripts use (`lobby?.members.map(...) ?? []`) and the traps.
import { check, summarize } from "../lib/check";

class Lobby {
    members: { name: string }[] = [];
    inner: Lobby | null = null;
    nothing: string | null = null;
    count: number = 0;
}

let evaluated: number = 0;

function touch(): number {
    evaluated++;
    return evaluated;
}

function names(lobby: Lobby | undefined): string[] {
    return lobby?.members.map((member) => member.name) ?? [];
}

function size(lobby: Lobby | null): number | undefined {
    return lobby?.members.length;
}

async function later(value: Lobby | null): Promise<Lobby | null> {
    return value;
}

export async function run(): Promise<string> {
    const lobby = new Lobby();
    lobby.members.push({ name: "a" });
    lobby.members.push({ name: "b" });

    check("map through a present receiver", names(lobby).join(",") === "a,b");
    check("map through an absent receiver is empty", names(undefined).length === 0);
    check("length through a present receiver", size(lobby) === 2);
    check("length through a null receiver is undefined, not null", size(null) === undefined);

    const none: Lobby | null = null as Lobby | null;
    evaluated = 0;
    const skipped = none?.members.map((member) => member.name + touch());
    check("the whole chain is skipped on null", skipped === undefined && evaluated === 0);
    const viaIndex = none?.members[touch()].name;
    check("an index is not evaluated after a cut", viaIndex === undefined && evaluated === 0);
    check("two hops, the second absent", lobby.inner?.inner?.count === undefined);
    check("two hops through a null middle", lobby.inner?.members.length === undefined);
    check(
        "a null read by the chain stays null",
        lobby.inner === null && lobby?.nothing === null && lobby?.nothing !== undefined
    );
    check("a present member through the chain", lobby?.count === 0 && lobby?.members[1].name === "b");

    const awaited = (await later(null))?.members.length;
    check("await in the chain root", awaited === undefined && (await later(lobby))?.members.length === 2);

    const moment: Date | null = null as Date | null;
    check("method call on a null receiver", moment?.getTime() === undefined);
    return summarize();
}

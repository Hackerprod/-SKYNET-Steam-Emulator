import { res } from "../../../framework/backend";
import { BASE } from "./limits";

export const FIRST_LIMIT = BASE + 1;

export function handle(): unknown {
    return res.text("first");
}

export function describe(): string {
    return pick();
}

function pick(): string {
    return "first-private";
}

import { BackendResponse, res } from "../../../framework/backend";
import { FIRST_LIMIT } from "./first";

export const SECOND_LIMIT = FIRST_LIMIT + 1;

export function handle(): BackendResponse {
    return res.text("second");
}

export function describe(): string {
    return pick();
}

function pick(): string {
    return "second-private";
}

// The static hosts of the game: client-files (region list, avatar pictures) and landingpage (news index, entries,
// images). Content is SYNTHETIC and only has the structure the real files have; pictures are one transparent pixel.
import { BackendRequest, BackendResponse, enc, res } from "../../framework/backend";
import { accessDenied } from "./http";

const NAME_SHAPE = /^[A-Za-z0-9_.-]{1,96}$/;
const LANG_SHAPE = /^[a-z]{2}(-[A-Za-z]{2,4})?$/;
const PIXEL_PNG = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";
const STREAM = "application/octet-stream";

// Version folders of the news index; the meta document points the game at them.
const VERSIONS: Record<string, string> = {
    news: "000000000000000000000001",
    collection: "000000000000000000000002",
    mounts: "000000000000000000000003"
};

export function handleRegionList(): BackendResponse {
    const doc = {
        Regions: [
            {
                Name: "synthetic",
                LocalizationKey: "00000000000000000000000000000001",
                RawNames: ["synthetic_a", "synthetic_b"]
            }
        ]
    };
    return res.text(JSON.stringify(doc), 200, STREAM);
}

function picture(): BackendResponse {
    return res.bytes(must(enc.fromBase64(PIXEL_PNG)), "image/png");
}

function must(bytes: Uint8Array | null): Uint8Array {
    return bytes == null ? new Uint8Array(0) : bytes;
}

export function handleAvatar(req: BackendRequest): BackendResponse {
    return NAME_SHAPE.test(req.param("file")) ? picture() : accessDenied();
}

export function handleLandingImage(req: BackendRequest): BackendResponse {
    if (!NAME_SHAPE.test(req.param("file"))) {
        return accessDenied();
    }
    return res.bytes(must(enc.fromBase64(PIXEL_PNG)), STREAM);
}

export function handleLandingMeta(): BackendResponse {
    const doc = {
        news: { version: VERSIONS.news },
        collection: { version: VERSIONS.collection },
        mounts: { version: VERSIONS.mounts },
        region_key: "steam"
    };
    return res.text(JSON.stringify(doc), 200, STREAM);
}

export function handleLandingEntries(req: BackendRequest): BackendResponse {
    const kind = req.param("kind");
    const version = VERSIONS[kind];
    if (version === undefined || req.param("version") !== version || !LANG_SHAPE.test(req.param("lang"))) {
        return accessDenied();
    }
    const entries = [
        {
            id: version + "-0",
            title: "Synthetic entry",
            subtitle: "Placeholder text",
            scheduleName: "",
            image: "placeholder.png",
            category: kind,
            source: "br://Open_URL,https://example.invalid/"
        }
    ];
    return res.text(JSON.stringify(entries), 200, STREAM);
}

// The content host: the manifest and the files it lists.
import { BackendRequest, fallthrough, fixtures, res } from "../../framework/backend";

function safeSegment(value: string): boolean {
    return value.length > 0 && !value.includes("..") && !value.includes("\\") && !value.includes(":");
}

export function handleManifest() {
    return res.text(fixtures.text("manifest.json.txt"), 200, "application/json", [
        ["Cache-Control", "public, max-age=60"],
        ["Last-Modified", "Tue, 27 Oct 2026 04:15:53 GMT"],
        ["ETag", 'W/"68149dd2ae77ba27978e834dd0053a3d"']
    ]);
}

// Files named by the manifest are served from fixtures/cdn/files/<dir>/<name>; a file this module does not have is
// requested from the real content host instead.
export function handleContentFile(req: BackendRequest) {
    const dir = req.param("dir");
    const name = req.param("name");
    if (!safeSegment(dir) || !safeSegment(name)) {
        return fallthrough();
    }
    const path = `cdn/files/${dir}/${name}`;
    if (!fixtures.exists(path)) {
        return fallthrough();
    }
    const type = name.endsWith(".json") ? "application/json" : "application/octet-stream";
    return res.bytes(fixtures.bytes(path), type, 200, [["Cache-Control", "public, max-age=60"]]);
}

# Dota schema generator

Regenerates the C# GC message contracts (`SKYNET server/Services/GameCoordinator/Generated`) from the
protobuf descriptors that the game's own `client.dll` and `server.dll` embed, so the server speaks
exactly the schema of the installed game build. It is a developer tool, not part of the shipped server.

```powershell
dotnet run --project DeveloperTools\DotaSchemaGen -- --dota "D:\SteamLibrary\steamapps\common\dota 2 beta"
```

Options: `--repo <root>` (default: found from the current folder), `--out <folder>` (default: the
`Generated` folder), `--dry-run` (run every check, write nothing). The game is only read, never started.

## What it does

1. Scans both DLLs for serialized `FileDescriptorProto` blobs (plain, uncompressed). Identical files of
   both DLLs are merged; two different blobs with the same name abort the run.
2. Applies the custom-option wire fix: the game stores its own options in `FieldOptions` / `FileOptions` at
   field numbers that newer `descriptor.proto` versions use with another wire type, which makes stock
   parsers reject the file. Such fields are moved to a high number (kept as unknown fields). Any shifted
   field that is not on the known list (`AllowedShifts`) aborts the run, as does a build without any
   packed / deprecated / map-entry option.
3. Keeps the files of the allowlist (`AllowedRoots` in `Program.cs`) plus their import closure; an
   import that is not embedded aborts the run.
4. Prints those descriptors back as `.proto` text in memory (maps folded back to `map<k, v>`; services,
   extension definitions and the game's custom options are dropped), parses that text with
   `protobuf-net.Reflection` and emits the C# with the same generator `protogen` uses.
5. Refuses to continue when a generated top level type has the same name as a hand-written type outside the
   tool's own files (for example `LegacyDotaGcContracts.cs` or `Generated\SteamDatagram`).
6. Replaces the top level `*.cs` files of the output folder and writes `_schema.json`: the build numbers
   from `steam.inf`, the Steam build id, one SHA-256 per descriptor and one over all of them. Re-running
   on the same build gives byte-identical output.

The `.proto` text, the descriptor blobs and the DLLs are never written into the repository.

After a run: build the server, run `SKYNET server\GC\tools\generate-contracts.ps1 -AppId 570`, then
`npm test` in `SKYNET server\GC\570` and `--verify-gc-ts`.

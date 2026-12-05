# Adding a language

The web UI (server) and the launcher each find their languages at start-up. English and Spanish are built in; any other language is a drop-in file, no rebuild needed. Server and launcher have separate packs (different texts), so translate the one you want, or both.

1. Export the English template (every key, current wording):
   - server: `"SKYNET server.exe" --export-language-template ru.json`
   - launcher: `"SKYNET Steam Client.exe" --export-language-template ru.json`
2. Translate the values in `ru.json`. Do not change the keys or the `{0}`, `{1}` placeholders. Set `Lang.NativeName` (server) or `Loc.NativeName` (launcher) to the language's own name, for example `Русский`; this is what the language menu shows. The file name is the language code (`ru`, `pt-BR`, `de`).
3. Put the file in a `languages` folder next to the exe (`languages\ru.json`) and restart. The language then appears in the web menu and in Options, and is picked automatically when the browser or Windows is set to it.

Notes:

- A key you leave out (or empty) shows the English text, key by key, so a partial translation works.
- A file with invalid JSON, a missing native name or a bad file name is skipped; the reason is written to the server console and to `launcher.log`. English can not be replaced; a pack named `es.json` overrides only the keys it contains.
- The server also reads `languages` under its content root. Packs are read once at start-up.
- Long words are the usual problem on phones: prefer short wording for labels (tiles, buttons, badges).

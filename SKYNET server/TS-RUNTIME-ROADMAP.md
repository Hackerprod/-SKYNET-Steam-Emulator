# TypeScript runtime roadmap: GC and backend modules as real TypeScript

Goal: the Game Coordinator scripts (`GC/`) and the backend modules (`Backends/`) are written as ordinary TypeScript. Every place where the code is roundabout only because the embedded Ts.NET runtime (`external/Ts.NET-Runtime`) lacks a normal language feature is a **workaround**. A robust Ts.NET (the runtime implements the feature) means robust GC and modules (the workaround is deleted, the idiomatic code runs). This file is the single list of those workarounds, the runtime item each one waits for, and the state of each. It is updated at the end of every cycle.

Audit date: 2026-12-01. Pinned runtime at audit time: `ab02046` (R27); since cycle 9 the pin is `3c9bdef` (runtime `origin/main` tip: `8d85bc7`..`d2aa409` RT-57, `7287f0f`/`1929af1` RT-47, `7223dc6`/`18d7aa6`/`3c9bdef` RT-53/RT-46); the pin of cycle 8 was `05d2809` (runtime `origin/main` tip: `8a84ed4` RT-10, `1856379` net8 conversions, `5e5de34` RT-11, `2a3aeca` RT-44, `10faed7` RT-46/RT-45, `98188a1` RT-50/RT-48/RT-49, `1db2888` RT-12a/RT-13, `d1a7d61` RT-12, `05d2809` RT-41/RT-19/RT-40/RT-39/RT-42); the pin of cycles 6 and 7 was `8b32149`, the tip of the runtime `origin/main` at that time (chain `412297e` .. `3c512bc` RT-07, `a898f76` RT-29/RT-30, `beae1de` RT-33, `c4c4fe3` RT-09/RT-08, `3f35324` RT-36/RT-38/RT-37, `8b32149` RT-25; the pin of cycle 5 was `beae1de`; every earlier pin commit, `8788d5c`, `9800ada`, `793d943`, `7ea6da3`, `412297e`, is reachable from `main`, the earlier pins are kept in the state log). SKYNET's `.gitmodules` tracks `main`, so `git submodule update --remote` is a legitimate way to move the pin (still bump deliberately and run the Validation list). In cycle 1 the pin was `c7ea567` plus a local one-line patch (RT-00), now removed. Runtime `origin/main` at the time of the first audit: `c7ea567` (closes the Game Coordinator roadmap items GC-01..03 and GC-05..16; GC-04 open). All entries below were found by reading the code; entries marked **unverified** have not been compiled against the runtime yet.

## Rules of the cycles

1. **Two actors.** SKYNET side (this repo): rewrites the TypeScript the way TypeScript is written, deletes the workaround, deletes the lint rule and the README "subset" line that existed only because of the limit. Runtime side (the laptop session, repo `Ts.NET-Runtime`): implements the missing feature with its own agent cycle (proposer, proposal validator until PASS, implementer, implementation validator until PASS) and a reproduction test script that fails before the fix and passes after.
2. **SKYNET never adds a workaround for a runtime gap.** A gap is reported with: input, expected result, actual result, and the exact TypeScript the code should be able to use. The runtime side fixes it; SKYNET waits.
3. **Order inside a cycle.** SKYNET side changes the code first (the SKYNET validation is expected to fail on the items the runtime does not support yet); the runtime side implements; the pin is bumped; SKYNET validation must pass. Every cycle ends with all SKYNET checks green (see "Validation") and with this file updated.
4. **Pin.** The submodule pin moves only to a commit whose runtime test suite is green on both targets (`net8.0` and `net9.0`; SKYNET builds the `net8.0` one). The net8.0 fix (RT-00) is delivered in 1f995b2, so no local patch is used any more.
5. **Nothing is pushed** to the SKYNET `master` without the owner saying so.

## Validation (every cycle ends green)

- `dotnet build` of `SKYNET server` (net8.0).
- `--verify-gc-ts`, `--verify-backends`, `--verify-netrelay`, `--verify-persistence`, `--verify-webapi`, `--verify-identity`.
- `npm test` in `SKYNET server/Backends` (typecheck, lint, prettier, boundaries, host functions, VM harness).
- The Dota game coordinator smoke test (`gc_smoke/smoke.py`, own server instance; 119/119 at R27, 7ea6da3, 412297e beae1de, 8b32149 and 05d2809).
- End to end: the sample game (AppID 3678970) launched through the launcher reaches gameplay against the `tbh` module (authorize, websocket, 18+ emulated requests, no TLS failures); a real Dota lobby on this PC.
- Byte-for-byte: every fixture response of `tbh` is unchanged after a rewrite of its helpers (the fixtures are hashed).

## Runtime-side work items

| ID | Runtime item | State |
|---|---|---|
| RT-00 | Build on `net8.0`: `Convert.ToHexStringLower` (.NET 9 only) in `src/TypeSharp.Semantics/Binder/BoundTree.cs:33` (commit GC-15 dadec9e) breaks the SKYNET build; replace with an API that exists on both targets, build and test both | DONE: closed by 1f995b2 (pin 8788d5c builds on net8.0 without a patch) |
| RT-04 | GC-04: a number that comes from the host (`beJsonParse` gives Int32/Int64/Double by text) and the same number as a literal are different runtime types; `1700000000123 === 1700000000123.0` is false. JS has one `number` type; BigInt/uint64/bigint-keyed Map/Set must stay intact | DONE: delivered by 8788d5c (cycle 2). Int32, Int64 and Float64 are one `number` class, compare `===` by value (also as Map/Set keys); `bigint` stays a separate class (`5n === 5` false); `JSON.parse` gives an exact Int64 for integer tokens beyond 2^53 that fit a long |
| RT-05 | Imported function used as a value (`app.post(path, handleAuthorize)`) is evaluated as its result | DONE: 7ea6da3 (cycle 3): same-named functions in several files, aliases, barrels, `export default name;` and `import * as m` link correctly. The literal symptom never reproduced at 8788d5c or 7ea6da3 (six shapes tried); what failed before was a second exported function with the same name ("Function 'handle' not found", entry `run` plus another module's `run` recursing). Locked by the `tests/vm/modules` suite |
| RT-06 | Module-level `const` imported from another file is not initialised yet when read at module load (and const-to-const aliases across files can read 0) | DONE: 7ea6da3 (cycle 3). Module initialisers run in dependency order (before: alphabetical by initialiser name, so a const-of-const chain across three files read null). Locked by the three-file const chain in `tests/vm/modules` |
| RT-07 | `decodeURIComponent`, `encodeURIComponent`, `URLSearchParams` | DONE: 3c512bc (cycle 5). `decodeURIComponent`, `decodeURI`, `encodeURIComponent`, `encodeURI` follow ECMAScript (a malformed or lone-surrogate input throws a `URIError` with `name` and `message` "URI malformed"); `URLSearchParams` follows WHATWG (parsing never throws, bad UTF-8 becomes U+FFFD; `keys()/values()/entries()` and `for..of` give snapshot arrays) |
| RT-08 | Method shorthand and interface method members in object literals/interfaces fail; callbacks must be function-typed properties | DONE (c4c4fe3, cycle 6): method shorthand incl. async and computed names, optional interface method `m?(): R`, `interface B extends A, C<T>`; `get`/`set`/generator in an object literal is one diagnostic; `this` inside a shorthand method or a nested arrow is a compile error (RT-08b, open) |
| RT-09 | Union of `Promise<T>` and plain return does not type-check (handler type weakened to `any`) | DONE (c4c4fe3, cycle 6): recursive `Awaited`, async lambdas to `R \| Promise<R>`, `await` of `Response \| Promise<Response>` |
| RT-10 | `T \| null` class fields do not narrow after a null check | DONE (8a84ed4, cycle 8): path narrowing for locals, parameters, `this.x` and member paths after `!== null`, `!= null`, truthiness, `typeof` and early exits, declared types preserved. Not narrowed (compile error "Cannot return 'number?' ..."): a write inside a loop that reads the value, a closure reading a narrowed `this.x` or a later-reassigned local, shadowing, a re-assignment as the narrowing (`if (!this.x) { this.x = ...}`), `!== undefined` alone on a type that holds `null`. Locked by `tests/vm/narrowing` (22 checks) |
| RT-11 | Optional chain does not short-circuit the whole chain (`lobby?.members.map(...)`) | DONE (5e5de34, cycle 8): once a `?.` meets null or undefined the rest of the chain is not evaluated and the result is `undefined`; assignment to a chain is a parser error. Locked by `tests/vm/optionalchain` (12 checks); S-47 closed |
| RT-12 | Cross-module `class X extends Error` and cross-module `instanceof` | DONE (d1a7d61, 1db2888 RT-12a, cycle 8): builtin `Error` class types (`name` "Error", `String(e)` "Error: msg", `message` not enumerable, own fields of a subclass serialise), `instanceof` across modules through a class lineage table (bytecode v20), narrowing in `catch`; `TypeSharpScriptException` (a subclass of `InvalidOperationException`, same `Message`) for script errors. Locked by `tests/vm/errors` (24 checks). SKYNET keeps the tagged `failure()` object by decision (S-20) |
| RT-13 | `Object.entries`, `Object.values`, `Object.assign` (GC-08 added only `Object.keys`, on supported values; verify host objects) | DONE (1db2888, cycle 8): `Object.values/entries/assign/hasOwn/fromEntries`, destructuring in `for..of` and parameters, host dictionary option. Measured at 05d2809: `Object.keys/values/entries/assign` work on literals, `JSON.parse` results, a class instance (own fields only) and host-returned objects (`store.get` row, nested value, `store.list` item, `req.json()`); `Object.keys(new Map())` throws `TypeError: Object.keys requires a supported ordinary value`. Locked by `tests/vm/lang` |
| RT-14 | Getters/setters in object literals (`Expected identifier, got OpenParen`) and `readonly` class fields assigned in the constructor (`Cannot assign to readonly member`); class getters/setters work at c7ea567 | open |
| RT-15 | Tuple types in signatures and returns (GC-05 covers only array literals of pairs); `Record<K,V>` beyond `Record<string, number>` and field mutation (GC-13); enum values across files (GC-12 covers reads of simple numeric members in the same file) | DONE for `Record` (3f35324 RT-37, cycle 6: values of any type incl. functions, `number` keys, string-union keys, nested reads, arity errors) and for tuples; `enum` values across files still open |
| RT-16 | Integer literal above 32 bits passed to a `number` parameter fails (`Number("1781918434515")` workaround) | DONE: 9800ada (cycle 3). Integer literals up to 2^63-1 are accepted wherever a `number` is expected (call argument, typed const, `return`, object and array elements, `Map` keys, negative literals, inferred const). Limit: a literal of 2^63 or more does not compile, see RT-31. Locked in `tests/vm/data` |
| RT-17 | `TextDecoder` (GC-09 added `TextEncoder.encode` only) | open |
| RT-18 | `GC-03` follow-up: host functions can throw recoverable exceptions; SKYNET's host (`BackendRuntimeCache.Guard`) still swallows everything and returns null | closed by S-30 (189b026): the host marks I/O and database faults with `TsRecoverableHostException` |
| RT-19 | A regular expression literal that starts with `=` does not lex: `"abc==".replace(/=+$/, "")` | DONE (05d2809, cycle 8): regex lexing by context. Measured: `/=+$/`, `/=$/`, `.split(/=/)` give the JavaScript results; S-10 closed. Locked by `tests/vm/lang` |
| RT-20 | `Object.keys` on an object returned by a host function (`store.get` row, nested value) | DONE (cycle 8, measured at 05d2809, delivered with RT-13): the key list of a store row, of a nested value, of a `store.list` item and of `req.json()`; S-14 closed (`json.keys` is `Object.keys`) |
| RT-21 | `BigInt` value `.toString()`: expected the decimal text, actual compile error `No member 'toString' on type 'bigint'` (`String(v)` works) | open |
| RT-22 | `new TextEncoder().encode(x)` with `x: any`: expected accepted, actual compile error "accepts zero arguments or one primitive string" (a `string` argument works) | open |
| RT-23 | `\d` in a regular expression matches non-ASCII decimal digits, unlike JavaScript where it is `[0-9]` | open (verify; `tbh` frame parsing uses `\d` on ASCII input) |
| RT-25 | A property that does not exist reads `null`, not `undefined`, on a `JSON.parse` result and on a host object: `x.missing === undefined` is false, `x.missing === null` true (a `Map.get` miss is `undefined`). Expected: `undefined` as in JavaScript | DONE (8b32149, cycle 6): an absent member reads `undefined` (object literal, `JSON.parse`, host object, class field without initialiser), an explicit `null` stays; `0 === null` is false; host `GetField` gives `TsVoid`; SKYNET keeps `== null`, S-64 |
| RT-26 | A negative bigint literal: `-5n` was typed `number`, and `(-5n) === (-5n)` threw `OverflowException` | DONE: 793d943 (cycle 3). `-5n` is a `bigint`, `-5n === BigInt(-5)`, `~5n`, `x++` on a bigint member work. Still open and unused by SKYNET: `+x` and `**` on bigint, `~` and `++` on `uint64`. SKYNET had no `BigInt(-5)` to replace; locks in `tests/vm/data` |
| RT-27 | Static integer division truncated: `const s = 3000000000; s / 7` gave 428571428, `[1,2,3].length / 2` gave 1, literal `7 / 2` gave 3; JavaScript has only `number`, `/` must not truncate | DONE: 412297e (cycle 4). `/` and `%` follow JavaScript for every static integer operand (`7 / 2` is 3.5, an exact quotient is the integer, `%` stays exact for 64-bit values, `-4 % 2` is -0); bigint and uint64 still divide as integers; assigning a quotient to an `int32`/`int64` target or an inferred integer member is a compile error unless truncated with `(a / b) \| 0`; `/=` and `%=` follow. Locked by `Backends/tests/vm/numbers` |
| RT-28 | A division of two integer literals by zero (`7 / 0`) was a runtime fault `InvalidOperationException: Division by zero` that killed the whole script/suite; JavaScript gives `Infinity` | DONE: 412297e (cycle 4). `x / 0` is Infinity or -Infinity, `0 / 0` and `x % 0` are NaN, float32 `/ 0` too; the bitwise operators and shifts on numbers wrap with ToInt32 as in JavaScript (a Float64 operand above 2^31 no longer saturates). Locked by `tests/vm/numbers` |
| RT-29 | Statements other than declarations, `const`/`let` initialisers and calls are silently dropped at the top level of a file: `let n = 0; if (true) { n = 5; }` leaves `n` 0, same for a bare block, `for`, `while` and `try`/`catch`; `a = 5;`, `b++`, `c += 3`, `arr.push(1)` do run. Expected: executed at module initialisation like JavaScript, or a compile diagnostic. Same at 8788d5c and 7ea6da3; SKYNET has no such statement | DONE: a898f76 (cycle 5). Top-level `if`, `for`, `while`, `try`, `switch` and blocks run in order at module load; `export let a = 1, b = 2` and destructuring declarations work; `return` at the top level is a compile error |
| RT-30 | The same exported class name in two files compiles without a diagnostic and the fields are `null` in both (`export class Box { v: string = "boxA"; ... }` in `a.ts` and `b.ts`, each `new Box()`: expected `boxA`/`boxB`, actual `null`; methods work only inside the declaring file and fail with `Function 'Box::get' not found` when called from another file). Expected: it works or it is a compile error. SKYNET has no duplicated class name | DONE: a898f76 (cycle 5), mitigated: the build fails with `Class 'X' is declared in both 'a.ts' and 'b.ts'` (empty classes are exempt). RT-30b (per-module class identity, so that two files can each own a class `Box`) is open on the runtime side |
| RT-31 | An integer literal of 2^63 or more does not compile: `f(9223372036854775808)` fails with "Value was either too large or too small for an Int64". Expected: it compiles as a `number` (double) like JavaScript. Workaround for users: `1e20` or a bigint. Found while validating RT-16 | open, reported (cycle 3) |
| RT-32 | A fractional array index is truncated: `[10, 20, 30][1.5]` gives 20 | DONE (10faed7 RT-45, cycle 8): a read with a fractional, negative or NaN index is `undefined`, a write throws `TypeError: Cannot set non-index property '1.5' on an array`. Locked by `tests/vm/conversions` |
| RT-33 | Number to text follows the host culture and prints Infinity as an infinity sign: `"" + 3.5` and the template literal give "3,5" under a comma culture, a statically typed `x / 0` concatenated gives U+221E instead of "Infinity"; `String(x)`, `JSON.stringify` and the `any` lane give "3.5" / "Infinity". Expected: invariant culture everywhere. SKYNET concatenates no fraction or Infinity (setting an invariant culture in the server is an owner decision, not done) | DONE: beae1de (cycle 5). Number to text is ECMAScript `Number::toString` whatever the host culture (`"" + 3.5` is "3.5", `Infinity`, `-Infinity`, `1e+21`, `1e-7`, `-0` is "0", numeric object keys). Open on the runtime side: RT-33b (a `float32` keeps its own digit choice), RT-33c (CA1305 in the runtime build); neither is reachable from SKYNET code |
| RT-34 | Static bigint division by zero is not catchable: `const a = 7n; const z = 0n; try { a / z } catch (e) {}` ends the script with `InvalidOperationException: Division by zero` (the `any` lane throws a catchable error; docs say a catchable RangeError). Same at 7ea6da3. SKYNET divides bigint only by non-zero constants | open, reported (cycle 4) |
| RT-35 | (a) `const a: uint32 = 7` and `const a: float32 = 1` do not compile (only `int32`/`int64` accept integer literals); (b) `Object.is` does not exist ("No member 'is' on type 'Object'"), `-0` is observable only through `1 / x`. Neither is used by SKYNET | open, reported (cycle 4) |
| RT-24 | `JSON.parse` limits: input above 1 Mi characters or depth above 64 throws `RangeError`; expected a larger or configurable limit (request bodies reach 8 MiB) | open (SKYNET answers null for it, documented in `Backends/README.md`) |
| RT-36 | Nested generic closers `Map<number, Map<string, any>>` (`>>`) | DONE (3f35324, cycle 6) |
| RT-37 | `Record<K, V>` tables: values of any type incl. functions, `number` and string-union keys, nested reads, arity errors | DONE (3f35324, cycle 6) |
| RT-38 | Generic base arguments substituted for an inherited generic interface | DONE (3f35324, cycle 6) |
| RT-39 | Destructuring defaults do not parse | DONE (05d2809, cycle 8): `const { a = 5, b = 6 } = { a: null }` gives `a` null (a default applies to `undefined` only) and `b` 6. Locked by `tests/vm/lang` |
| RT-40 | `undefined` argument to a defaulted parameter | DONE (05d2809, cycle 8): `f(undefined)` gives the default. Locked by `tests/vm/lang` |
| RT-41 | Regex literal containing a double quote | DONE (05d2809, cycle 8): `'{"uid":123}'.replace(/"/g, "Q")` is `{QuidQ:123}`, `/"uid":\d+/g` replaces. Locked by `tests/vm/lang` |
| RT-42 | Nested `Record` element assignment | DONE (05d2809, cycle 8): `nested["a"]["z"] = 9` on an existing row writes it (`Record<string, number>` is folded into `Record<K, V>`). A write to a row that does not exist is RT-55 (open). Locked by `tests/vm/lang` |
| RT-43 | The `double` to integer conversions (array index, string and array method arguments, bitwise operators, timestamps) differ between net8 and net9+ for NaN, Infinity and values outside the Int32 range | DONE (1856379, cycle 8): explicit saturating helpers, the same answer on every .NET runtime; locked by `tests/vm/conversions`. Real net8.0 runtime run: UNVERIFIED in cycle 8 (this PC has only .NET 10 and runs the net8 build rolled forward) |
| RT-44 | Same-named local functions and arrows in one module collide | DONE (2a3aeca, cycle 8): unique emitted names; 0 same-named locals in SKYNET (`scan_lambda_names`) |
| RT-45 | Array index semantics of reads and writes (JavaScript: `undefined` for a read of a negative, fractional or NaN index, a failure for a write) | DONE (10faed7, cycle 8): see RT-32 |
| RT-46 | Expected-type propagation for array literals | DONE (10faed7, cycle 8): delivered together with RT-45, no SKYNET edit needed |
| RT-48 | `for (let ...)` bindings are per iteration | delivered, adopted, no module uses it (98188a1, inside pin 05d2809; SKYNET has no closure over a loop `let`) |
| RT-49 | A `let` arrow function can be reassigned and recursive | delivered, adopted, no module uses it (98188a1, inside pin 05d2809). The use before the initialiser is RT-58 |
| RT-50 | Local variables are slots keyed by symbols, not by names | delivered, adopted, no module uses it (98188a1, inside pin 05d2809) |
| RT-55 | Null and undefined write and read semantics. Measured at 3c9bdef: (a) a write to an inner row that does not exist is a silent no-op (`const n: Record<string, Record<string, number>> = {}; n["q"]["w"] = 1` leaves `n["q"]` `undefined`, no error; `n[k] ??= {}` first works); (b) `null.x` and `undefined.x` read `null` without an error, and the runtime announces a `TypeError` for them. Part (c) of cycle 8 (`&&=`/`||=` on a `number` or `string`) is delivered by RT-53 | open, stage notes pending (the runtime has not sent the stage notes for (a) and (b); SKYNET adds no workaround; the scans of G8 3.3 and 3.4 are the protection until it is delivered) |
| RT-47 | Link-safe function names are injective | DONE (7287f0f, 1929af1, cycle 9): module and function names with characters outside `[A-Za-z0-9_]` change form (`sub/x` becomes `sub_X2F_x`), plain names do not; a residual collision (`a`+`b_c` against `a_b`+`c`) throws `InvalidOperationException` naming both. 0 such names in SKYNET (G9 scan); locked by `tests/vm/logical` (module folders `sub-dir`, `sub_dir`, `sub/dir`) |
| RT-53 | Type of `a \|\| b` and `a && b` | DONE (7223dc6, 18d7aa6, 3c9bdef, cycle 9): the result is a union of the operands (`Truthy(A) \| B`, `Falsy(A) \| B`), a fresh literal widens like a ternary, `\|\|=` and `&&=` work on `number`, `string`, members and indexes (this closes part (c) of RT-55). Now an error: `const ok: boolean = s && s.length > 0` and `if (both)` with `const both = u && v` over `int32`/`float64` operands (TS2016). 0 such sites in SKYNET (G9 scan); locked by `tests/vm/logical` |
| RT-57 | Local overload signatures and duplicate function bodies | DONE (8d85bc7, 9e63b30, d2aa409, cycle 9): a local signature is a hoisted declaration only and the implementation is called; a name with signatures and no implementation is TS2391, two bodies with one name in one scope are TS2393 (a module-level duplicate used to be an unlocated verifier error, a block-level one silently took the last). 0 such sites in SKYNET; locked by `tests/vm/logical` (the two errors are compile-time, probed in cycle 9) |
| RT-58 | A `let` or function-valued `let` used before its initialiser must be a catchable `ReferenceError` | open (reported in cycle 9): input `const r = f(); let f = () => 1;`, expected a catchable `ReferenceError`, actual an uncatchable `InvalidOperationException: Value 'null' is not callable` (see RT-49). SKYNET has no such code (`scan_lambda_names`) |

## SKYNET-side work items

State legend: **NOW** = the runtime already supports it at the pin `c7ea567`; **PIN** = needs the pin bumped to `c7ea567` (after RT-00); **RT-xx** = waits for that runtime item; **KEEP** = legitimate, not a workaround. File paths are relative to `SKYNET server/`.

### A. Already supported at the pin, still worked around (stale)

| ID | Where | What the code does now | Idiomatic TypeScript | Why it existed | State |
|---|---|---|---|---|---|
| S-01 | `Backends/eslint.config.js:30-32` | Lint forbids `Date.now`, message "Date.now does not exist" | `Date.now()` | Runtime lacked it before R19 (`docs/date-statics.md`); the README bump 0410791 already removed it from the missing list | DONE (0f8024a) |
| S-02 | `Backends/framework/time.ts:1,4-5` | Uses `new Date().getTime()` ("the only Date features the runtime has") | `Date.now()` inside the `time.*` helper (the helper stays as public API) | same | DONE (0f8024a) |
| S-02b | `GC/570/modules/Lobby.ts:883` | `new Date().getTime()` | `Date.now()` | DONE (this commit) |
| S-03 | `Backends/tbh/modules/util.ts:42-61` (`daysFromCivil`, `isoSecondsToEpoch`) | Hand-written civil-date to epoch calculation | `Date.parse(iso) / 1000` | `Date.parse` missing before R19 | DONE (a4cd1b9) |
| S-04 | `Backends/tbh/modules/util.ts:16-40` (`jsonQuote`), used at `functions.ts:12`, tested at `tests/vm/tbh/main.ts:104` | Hand-written JSON string quoter | `JSON.stringify(inner)` | Old runtime wrote quotes as `"`; the README claim was removed in 0410791 and the runtime test `JsonStringifyWireTextTests` at ab02046 expects `\"`. Compare byte for byte against the captured fixture before deleting | DONE (a4cd1b9; `\b` and `\f` now serialise as the standard `\b` and `\f`, no fixture contains them) |
| S-05 | `Backends/tbh/modules/util.ts:33`, `tests/vm/tbh/main.ts:102`, README ~339 | `"\\" + "u00"` / control char built from a byte to avoid a `\u` escape | `"\u0000"` literal | Lexer did not read `\u` escapes; `LexerUnicodeEscapeTests` at ab02046 says it does. **unverified** | DONE (a4cd1b9) |
| S-06 | `Backends/tests/vm/lib/check.ts:11`, `tests/vm/tbhws/main.ts:186,194` | `n = n + 1` on module-level `let` | `n++` | R27 fixed `i++` on module-level let | DONE (0f8024a, a4cd1b9) |
| S-07 | `Backends/framework/crypto.ts:9,46`, `http.ts:72,82`, `notification.ts:41`, `functions.ts:25`, `tests/vm/tbh/main.ts:54,58` | local `x = x + 1` | `x++` | style leftover | DONE (0f8024a, a4cd1b9) |
| S-08 | `Backends/framework/jwt.ts:69-81` (`isBase64UrlText`) | charCode loop | `/^[A-Za-z0-9_-]+$/.test(s)` (`.test` already worked at the pin) | never forced by a limit | DONE (0f8024a) |

### B. Regular expressions (GC-02 replace/split, GC-10 exec)

| ID | Where | Now | Idiomatic | State |
|---|---|---|---|---|
| S-10 | `Backends/framework/crypto.ts` (`stripPadding`) | `s.replace(/=+$/, "")` | DONE (cycle 8, RT-19): the loop and its comment are deleted |
| S-11 | `Backends/tbh/modules/notification.ts:173-206` | `isDigit` + scan loop parsing the `42<ack>[...]` frame | `/^42(\d*)(.*)$/.exec(text)` | DONE (a4cd1b9) |
| S-11b | `Backends/tbh/modules/functions.ts:277-287` (`withFreshNonce`) | digit scan by hand; the text is kept raw on purpose | regex replace of the nonce digits | DONE (a4cd1b9; only the digit loop removed, the text stays raw) |
| S-11c | `Backends/tests/vm/tbh/main.ts:50-60` (`maskNonce`) | digit loops | regex replace | DONE (a4cd1b9) |
| S-12 | `Backends/eslint.config.js:17-20` | forbids every regex literal, even `.test` | allow regex | DONE (0f8024a) |
| — | `Backends/framework/router.ts:1,301` | path split by segment | | KEEP (router design, not a limit) |

### C. JSON, Object, TextEncoder

| ID | Where | Now | Idiomatic | State |
|---|---|---|---|---|
| S-13 | `Backends/framework/json.ts:23` (`json.parse` over host `beJsonParse`); ~25 call sites: `http.ts:183`, `jwt.ts:108`, `fixtures.ts:194`, `notification.ts:207`, tests; plus `runtime-globals.d.ts`, `Services/Backends/TsJson.cs`, the VM harness fake, `tools/verify-host-functions.ps1`, lint `eslint.config.js:21-24` | `JSON.parse` was missing, so the host parses and hands back runtime values | `try { JSON.parse(text) } catch { null }` | DONE (0f8024a); a parsed integer above 2^31 is now `===` its literal and one above 2^53 that fits a long is an exact Int64 (RT-04 delivered by 8788d5c, no code change needed); `json.parse` answers null for SyntaxError and RangeError (RT-24) |
| S-14 | `Backends/framework/json.ts` (`json.keys`) | `Object.keys(value)` after the `null`/non-object guard | DONE (cycle 8, RT-13, RT-20): the `for..in` wrapper is deleted; `json.keys` stays as API (returns `[]` for a non-object) |
| S-15 | `Backends/eslint.config.js` | forbids all `Object.*` | DONE (cycle 8): the rule is deleted (RT-13, RT-20 measured); the `instanceof` and `class extends` rules stay (S-20) with messages that say the tagged `failure()` object is a decision, and `tests/vm/errors` is exempt from them |
| S-16 | host `beUtf8Encode`; 7 uses: `crypto.ts:15`, `http.ts:78,220,227,237,243`, `ws.ts:546`; lint `eslint.config.js:33` | host function because `TextEncoder` was missing | `new TextEncoder().encode(s)`; public `enc.utf8` helper stays | DONE (0f8024a); host functions 28 to 26 |
| S-17 | host `beUtf8Decode`, lint rule for `TextDecoder` | host function (null on invalid bytes is an API choice) | `new TextDecoder().decode(b)` | RT-17; KEEP the null-on-invalid behaviour as API if wanted |

### D. Host functions that never throw

| ID | Where | Now | Idiomatic | State |
|---|---|---|---|---|
| S-30 | `Services/Backends/BackendRuntimeCache.cs:226-246` (`Guard`), `BackendExchangeApi.cs:39`, `runtime-globals.d.ts:7-11`, README Errors section | Every host exception is swallowed, null returned, first fault recorded in `exchange.Failure`, request answers 500 after the handler returns. Comment: "TypeScript cannot catch it" | Host throws; script uses `try/catch` or lets it propagate | DONE (189b026) |
| — | host functions returning `null` on invalid input (bad JSON, base64, UTF-8, RSA key) | documented API | | KEEP |

### E. `Error`, `instanceof`, `enum`, tuples, `Record`, optional parameters, `+`

| ID | Where | Now | Idiomatic | State |
|---|---|---|---|---|
| S-20 | `Backends/framework/errors.ts` (`failure()`, `isFailure()`), used in `router.ts:141,189`, thrown from many files; lint `eslint.config.js` | Tagged plain object instead of `class X extends Error` + `instanceof` | UNBLOCKED by RT-12 (probe B at 05d2809: `class Failure extends Error` thrown through another file, `instanceof Failure` and `instanceof Error` true, own fields kept, `name` stays "Error"); kept open on purpose: moving every thrower and `router.ts` is behaviour scope beyond adoption. The comment of `errors.ts` now says the object is a decision (E12). Next cycle |
| S-21 | `Backends/framework/http.ts:5` (`HeaderPairs = string[][]`), `tbh/modules/auth.ts:34-44` (`playerIdentity(): string[]`), lint `eslint.config.js:35` | arrays instead of tuples | `[string, string][]` / `[string, string]` return, or an object (design choice for `playerIdentity`) | DONE (0f8024a, verified in cycle 6: tuples, 3-tuples, tuple parameters, `Record<string, [string, number]>` compile at `8b32149`); RT-15 keeps only `enum` across files |
| S-22 | `Backends/eslint.config.js:11` (`enum`), `Record` rules | `enum` and `Record` banned | local numeric enum reads; `Record<string, number>` | DONE (cycle 6): the `Record` rule is deleted (RT-37, 3f35324), the `enum` rule stays (RT-15 enum across files) |
| S-23 | `Backends/eslint.config.js:51-54` | forbids `(x?: T) =>` | allow | DONE (0f8024a) |
| S-24 | `Backends/framework/json.ts:48-57` (`asString`, `asNumber`), README "never use `+` on untyped values" | helper coercions | `+` or template literals | DONE (0f8024a): README bullet and comment removed, helpers stay as API |
| S-25 | `Promise.resolve` | no occurrences | | n/a |

### F. Not on the runtime roadmap (real limits, reported as RT-05..RT-15)

| ID | Where | Now | Idiomatic | Runtime item |
|---|---|---|---|---|
| S-40 | `Backends/framework/http.ts:53-87` (`percentDecode`), `134-162` (`queryParam`) | hand-written percent decoding and query parsing | `decodeURIComponent`, `URLSearchParams` | DONE (cycle 5): `URLSearchParams` for the query (`queryParam` is `params.get`), `decodeURIComponent` for path segments in `router.ts`, a malformed path escape is `400 {"error":"malformed percent-encoding in the path"}`; `percentDecode`, `hexValue` and `HEX_DIGITS` are deleted (RT-07) |
| S-41 | `Backends/tbh/main.ts:394,404,405,411,412` | `(req) => handleX(req)` wrappers | `app.post(path, handleX)` | DONE (1eb4239, cycle 3): the wrappers are removed (`app.post(path, handleX)`); the symptom never existed in the tbh layout (the whole harness passes with and without them at 8788d5c too), RT-05 |
| S-42 | `Backends/tbh/modules/notification.ts:222` (`notificationHandlers()` builder function) | function that builds the handler table at call time | module-level `const handlers = {...}` imported elsewhere | DONE (1eb4239, cycle 3): `notificationHandlers` is a module-level `const` of type `WsHandlers` imported by `main.ts` (`app.ws("/socket.io/", notificationHandlers)`); the old runtime crashed the `tbhws` suite on it, RT-06 |
| S-43 | `Backends/framework/ws.ts:477-486`, lint `eslint.config.js:47-50` | handlers as function-typed properties (`open: (c) => ...`) | method shorthand / interface methods | DONE (cycle 6): `WsHandlers` has optional methods `open?`, `message?`, `close?`; `notification.ts` uses method shorthand; lint: getters, setters and `this` in object-literal methods stay banned (RT-08, c4c4fe3) |
| S-44 | `Backends/eslint.config.js:40-46` | object-literal getters and `readonly` fields assigned in the constructor banned (class getters/setters are allowed since cycle 1) | allow | RT-14 |
| S-45 | `Backends/framework/http.ts:45` (`Handler = (req) => any`), `router.ts:270` (`Before`) | return type weakened to `any` | `Response \| Promise<Response>` | DONE (cycle 6): `Handler = (req) => BackendResponse \| Fallthrough \| Promise<...>`, new `Guard` type for `use()`; `router.ts` and `ws.ts` lose their `any` handler types (RT-09, c4c4fe3) |
| S-46 | `Backends/framework/http.ts` (`textCache`) | `T \| null \| undefined` field | DONE (cycle 8, RT-10): `text()` tests `this.textCache` directly (`if (this.textCache !== undefined) return this.textCache;`), no local copy |
| S-47 | `GC/570/modules/Lobby.ts` `buildInviteObject` | `lobby?.members.map(...) ?? []`, `lobby?.customGameId ?? 0n` | DONE (cycle 8, RT-11): explicit checks and their comment deleted |
| S-48 | `GC/570/modules/shared/soIds.ts:39` | `DOTA_SO_WORKING_LOBBY_INVITE_CACHE = 2013` literal, because imported const-to-const aliases may read 0 | alias the shared const | DONE (1eb4239, cycle 3): `DOTA_SO_WORKING_LOBBY_INVITE_CACHE = DOTA_SO_DYNAMIC_LOBBY`, the alias reads 2013 at module load (old runtime: null, `--verify-gc-ts` failed), RT-06 |
| S-49 | `Backends/eslint.config.js:55-59` (`substr`, `globalThis`, `setTimeout`, `structuredClone`) | banned | | `for(;;)` is DONE (the runtime supports it, rule removed); the rest is not on the roadmap, harmless; decide per item whether the runtime should support it |
| S-50 | `Backends/tbh/modules/util.ts:69-89` (`leBytesToDecimal`) | manual decimal big-number arithmetic, comment: a 64-bit SteamID does not fit a number | `BigInt` (the GC already uses `BigInt`, e.g. `GC/570/modules/Items.ts:352-356`) | DONE (a4cd1b9) |
| S-51 | `GC/570/modules/Items.ts:360` (`containsNumber`) | loop | `Array#includes` | DONE (bc042a3) |

### G. GC-04 and the number types (RT-04)

| ID | Where | Now | Idiomatic | State |
|---|---|---|---|---|
| S-60 | `Backends/tests/vm/lib/check.ts:16-21` (`eq`) | compares through `JSON.stringify` "so Int32/Int64/Float64 host numbers and literals compare" | `===` / deep equal | DONE (cycle 2: scalars `===`, arrays/objects by JSON text because JavaScript has no structural `===`) |
| S-61 | `Backends/tests/vm/data/main.ts:25-26` | `back.uid == 1700000000123` with `eslint-disable eqeqeq` | `===` | DONE (cycle 2; the two json big-integer checks also lock exactness above 2^53 and a SteamID64) |
| S-62 | `Backends/tests/vm/crypto/main.ts:126` | `Number("1781918434515")` because a >32-bit integer literal passed to a `number` parameter fails | the literal | DONE (1eb4239, cycle 3): `time.iso(1781918434515)`; lock in `tests/vm/data`, RT-16 |
| S-63 | `GC/570/modules/Guilds.ts:604`, `Teams.ts:538` | `BigInt(String(accountId))` ("without BigInt on a double", commit 344756b) | `BigInt(accountId)` (used directly at `Economy.ts:143`) | DONE (cycle 2; equal bigint for Int32, Int64 and Float64 carriers) |
| S-64 | `Backends/eslint.config.js:76` (`eqeqeq` with `{null: "ignore"}`), ~52 `== null` uses | `== null` because a missing property is `null` not `undefined` | `== null` is idiomatic JS | KEEP (cycle 6: RT-25 is delivered, an absent member reads `undefined` and an explicit `null` stays `null`, so `== null` remains the one test for both; cycle 2: a missing property reads `null` (RT-25), `x === undefined` is false, `== null` is correct whichever way RT-25 is decided) |

### G9. Cycle 9 regression audit (pin 3c9bdef)

Measured with two scratch builds of the same tree (the TypeScript of HEAD on both), `old` (pin `05d2809`) and `new` (pin `3c9bdef`), then the live server restarted on the new build with the old TypeScript before the new suite was landed.

| ID | Finding | State |
|---|---|---|
| R1 | the pin alone: server build 0 errors, 28 warnings at both pins; `VmHarness` output byte-identical at both pins (688/688), `VmHarness compile` 2/2 at both; `npm test` (typecheck, eslint, prettier, boundaries, host-functions, vm) green on the new pin; `npm run gen:test` 9 pass; `GC/570` `tsc` clean | VERIFIED-WORKS |
| R2 | ten `--verify-*` switches, old build against new build: same line counts as cycle 8 (`gc-ts` 109 with 0 compile diagnostics, `backends` 160, `netrelay` 59, `persistence` 3, `webapi` 31, `identity` 56, `presence` 23, `friends` 55, `p2p` 35, `dota-cosmetics` 14), all exit 0; the only differences are random lobby ids, the content root path, the CA thumbprint, relay ports and one timing value (`5.0 s` against `5.1 s`) | VERIFIED-WORKS |
| R3 | Dota smoke (`gc_smoke/smoke.py`, own instance, scratch data root): 119/119 and 0 error lines at `05d2809` and at `3c9bdef` | VERIFIED-WORKS |
| R4 | tbh differential (63 masked lines, 48 checks): equal at both pins and equal to the cycle 6 and cycle 8 capture | VERIFIED-WORKS |
| R5 | live server restarted on the new build with the old TypeScript: 0 error lines in `D:\SkynetScratch\live_stdout.log` and `live_stderr.log` (the server writes only to stdout and stderr, redirected there by the launch command; no log file of its own), listening on 27080, 27081 UDP, 27082, 28009 UDP. The relay-borne `json.parse` bad-input request of cycle 8 was not repeated (it needs a TLS client through the net relay); `--verify-backends` covers the same path | VERIFIED-WORKS (relay request UNVERIFIED) |
| R6 | `GC/570` `eslint` could not be run on this PC (no `node_modules` in `GC/570`, the config does not resolve its packages) | UNVERIFIED |
| R7 | net8.0.10 real runtime pass | UNVERIFIED (skipped, as in cycle 8) |

Scan results (the compile of every module is the type-checker scan: RT-53 and RT-57 turn a violating site into a compile error, and there is none; `--verify-gc-ts` loads all of `GC/570` and `VmHarness compile` loads `tbh` and `_selftest` with 0 diagnostics):

| ID | Scan | Result | State |
|---|---|---|---|
| 9.1 | `\|\|`/`&&` result assigned to a `boolean` target, returned from a `boolean` function, or a `const x = a && b` over numbers used as `if (x)` | 0 diagnostics at the new pin in `GC/570`, `Backends` (framework, `tbh`, `_selftest`) and the tests; every `\|\|`/`&&` of the 33 files that use them already joins comparisons or booleans, or is a numeric fallback with a numeric target | SAFE |
| 9.2 | duplicate local function names in one scope, signatures without implementation | 0 TS2393, 0 TS2391 (a module-level same name in two files is not a duplicate: each file links its own) | SAFE |
| 9.3 | module and function names with `/`, `-`, space, `.`, or `a_b` against `a/b` | no such source file or function name under `Backends`, `GC/570` or the suites (module names `framework`, `tbh`, `_selftest`, `tests/vm/<suite>`, `modules`, `modules/shared`); no collision exception at load of `GC` or `tbh` | SAFE |
| 9.4 | `\|\|=` and `&&=` usage | 0 uses in source (`??=` is used in tests only) | SAFE |
| 9.5 | stale text about `\|\|`/`&&` as `bool` or about overloads | one: the README bullet "Does not compile: `&&=` and `\|\|=` on a value that is not a `boolean`" (removed, now under Works, with the new compile errors); the roadmap RT-55 part (c) (moved to RT-53). No comment or lint message in `.ts`, `.mjs` or `.ps1` files mentions either | FIXED |

Runtime gap found while writing `tests/vm/logical` (not caused by this pin, the same at `05d2809`; no workaround in SKYNET, the suite passes a typed local): input `function f(list: number[] | null): number { return list == null ? 0 : list.length; } f([9]);`, expected compiles, actual `Array element 1 has type '9', expected 'number[] | null'` and `Argument 1: cannot assign 'number[] | null[]' to parameter 'list' of type 'number[] | null'` (an array literal passed to a `T[] | null` parameter).

New suite of this cycle: `tests/vm/logical` (21 checks): operand typing of `||`/`&&`, `||=`/`&&=` on numbers and strings, a local overload, three module folders (`sub-dir`, `sub_dir`, `sub/dir`) exporting the same function name. No TypeScript in `GC/` or in the framework changed.

### G8. Cycle 8 regression audit (pin 05d2809)

Measured with two scratch builds of the same tree, `old` (pin `8b32149`) and `new` (pin `05d2809`), the old TypeScript on both, then with the new TypeScript on the repo build.

| ID | Finding | State |
|---|---|---|
| R1 | the pin alone (old TypeScript): server build 0 errors on both, 24 warnings at `8b32149` against 28 at `05d2809` (the 4 extra are `CS1718` in the runtime file `NumericConversion.cs`, 8 lines, none in SKYNET code); VM harness output byte-identical at both pins (560/560); `VmHarness compile` 2/2 at both | VERIFIED-WORKS |
| R2 | ten `--verify-*` switches (`gc-ts` 109 lines with the PASS and exit line, `backends` 160, `netrelay` 59, `persistence` 3, `webapi` 31, `identity` 56, `presence` 23, `friends` 55, `p2p` 35, `dota-cosmetics` 14), old build against new build: all PASS, the only differences are random lobby ids, the content root path, the CA thumbprint and relay ports | VERIFIED-WORKS |
| R3 | Dota smoke (`gc_smoke/smoke.py`, own instance, scratch data root): 119/119 and 0 error lines at `8b32149`, at `05d2809` with the old TypeScript and at `05d2809` with the new TypeScript; the PASS lines are equal apart from lobby ids | VERIFIED-WORKS |
| R4 | tbh differential (every route and the notification socket, 63 masked lines, 48 checks): equal at both pins, equal to the cycle 6 capture, equal with the new TypeScript | VERIFIED-WORKS |
| R5 | live server restarted on the new build with the old TypeScript: 0 error lines, `tbh` loaded; through the net relay `POST /backend-function/base/v1` with the body `{` and with 100 nested `[` answers 400 `{"error":"invalid JSON body"}` (the `json.parse` null path, no 500), `POST /data/gameLog/v2/DataSnap/1` with `{` answers 204, `GET /data/time/v1` 200 | VERIFIED-WORKS |
| R6 | bytecode v20: no `.tsb` or bytecode artifact is persisted anywhere in the server (`grep` over `*.cs`: none) | VERIFIED-WORKS |
| R7 | `json.ts:11` matches `e.name`: JSON.parse failures are a `SyntaxError` ("Invalid JSON document") and a `RangeError` ("JSON.parse exceeds supported limits") at `05d2809` (probe A); `json.parse("{")` and a 100-deep `[` give `null` | VERIFIED-WORKS |
| R8 | C# host catch filters: `GameCoordinatorScriptPlugin.cs:163` (`Function 'tick' not found`) and `BackendRuntimeCache.cs:196` (`WsEntryMissing`) match `InvalidOperationException` or its subclass `TypeSharpScriptException`, unchanged; the smoke log has no `GC script tick failed`; `--verify-backends` passes "a module without handleWs forwards the upgrade". `BackendRouter.cs:49`, `BackendWebSocketHost.cs:78,117`, `GameCoordinatorScriptPlugin.cs:170` catch `Exception` and only log; `FlowCallIndex.cs:83`, `DotaDedicatedServerSupervisor.cs:485/536/579`, `SteamApiStateService.IdentitySelfCheck.cs:58` do not catch runtime exceptions; no `GetType() ==` or `is InvalidOperationException`. No C# change | VERIFIED-WORKS |
| R9 | net8.0.10 real runtime pass (RT-43, RT-45 saturating conversions) | UNVERIFIED (skipped: this PC runs the net8 build rolled forward on .NET 10) |

Scan tables (the type-checker scanners `scan_optchain`, `scan_union`, `scan_lambda_names` over `Backends` and `GC/570`, plus grep):

| ID | Scan | Result | State |
|---|---|---|---|
| 3.1 | array index that can be negative, fractional or NaN (`x[expr]`, writes `x[i] = v`) | every write index is a loop counter bounded by `.length` (`Chat.ts:408`, `Lobby.ts:1032,1165,1175`), a literal 0 or 1 (`Lobby.ts:1371-1384`, `crypto.ts:54-55`), or an index guarded by `index < 0` (`Lobby.ts:1039-1063`, `1118-1137`; `teamDetails` is normalised to length 2); `Match.ts:251` guarded by `fallbackIndex < safeTeams.length`; `Match.ts:266` guarded by `states.length > 0`; `Items.ts:354` is a read (out of range reads `undefined` as before). `indexOf` is used 7 times as a comparison (`>= 0`, `< 0`), `lastIndexOf` once (`functions.ts:19`, guarded `at < 0`); `findIndex`: 0 uses | SAFE |
| 3.2 | `Object.keys/entries/values/assign` | 0 uses in `Backends` and `GC` outside tests before cycle 8; `json.keys` now calls `Object.keys` (E10) | FIXED (E10) |
| 3.3 | member read of a value that can be null or undefined (null reads give `null` at this pin, probe H) | optional chains: 53 sites in `GC/570` (all `?.` followed by `??` or a call on a union type), 2 in `Backends` tests; `scan_union`: 318 comparisons, 9 on an explicit `null \| undefined` union (`router.ts:129,169` `!= null`, `conduct.ts:18`, `http.ts:117`, tests). Decoded sub-messages are `null` when unset: `Lobby.ts:1011`, `Match.ts:122,269,274` hardened to `== null`/`!= null` (E4); `catalogItems` (`InventorySos.ts:176,247`, `Profile.ts:742`) and the other `!== undefined` sites (`Chat.ts:85,384`, `Lobby.ts:667,1032,1430,1437,1450`, `Party.ts:164`, `http.ts:117`, `tbh auth.ts:36`) are `Map`/context values, never a decoded sub-message | FIXED (E4) / SAFE |
| 3.4 | nested `Record`/index write to a possibly absent row (RT-55) | 0 `Record<` in non-test source, 0 hits of `]\[...]\s*(=\|+=)`; the writes `a[k].push(v)` are on `Map` values | SAFE (RT-55 open) |
| 3.5 | `Error`, `e.name`, `String(e)` | `json.ts:11` backed by probe A (R7); `uri` suite asserts `URIError:URI malformed` and keeps passing; `router.ts:50` unaffected; `gc.ts:1744` `String(error)` now reads "Error: msg" in `logDispatchError` (cosmetic, the smoke log scan sees no difference); no `JSON.stringify(e)`, `{ ...e }` or `Object.keys(e)` on an error; `router.ts:148,188,196` rethrow and test the tagged object | SAFE |
| 3.6 | destructuring defaults, defaulted parameters given `null` | 0 destructuring defaults in source; no call passes `null` to a defaulted parameter | SAFE |
| 3.7 | `let` arrows before their initialiser (`scan_lambda_names`: 1 function-valued local, 0 names declared twice), Record keys `constructor`/`toString` (ordinary keys, `tests/vm/lang`), regex literals (2 outside tests, `functions.ts:24` `/^\d*/` lexes), `catch` filters on runtime text (3.8) | none affected | SAFE |
| 3.8 | C# host catch filters | see R8 | SAFE |

Edits of this cycle: E1 `http.ts` `text()` (S-46), E4 `Lobby.ts:1011`, `Match.ts:122,269,274`, E6 `Lobby.ts` `buildInviteObject` (S-47), E9 `crypto.ts` `stripPadding` (S-10), E10 `json.ts` `json.keys` plus the lint rule (S-14, S-15), E12 `errors.ts` comment; E11 (S-20) not done; new suites `narrowing` (22), `conversions` (39), `optionalchain` (12), `errors` (24), `lang` (31).

Runtime gaps found by the probes (no workaround in SKYNET, reported as RT-55): (a) `&&=` and `||=` on a `number` or `string` variable do not compile: `let t = 1; t &&= 7;` expected 7, actual `Cannot assign 'bool' to variable of type 'number'` (same for `let e = ""; e ||= "x"`); (b) a write to an absent inner `Record` row is a silent no-op: `const n: Record<string, Record<string, number>> = { a: {} }; n["q"]["w"] = 1;` expected a row `q`, actual `n["q"]` stays `undefined` and nothing throws; (c) `const r = f(); let f = () => 1;` expected a catchable error, actual an uncatchable `InvalidOperationException: Value 'null' is not callable`.

### G6. Cycle 6 regression audit (pin 8b32149)

| ID | Finding | State |
|---|---|---|
| R1 | whole-suite comparison beae1de against 8b32149 with the old TypeScript: VM output byte-identical (499/499), the six `--verify-*` identical, Dota smoke 119/119 at both pins, 47 masked `tbh` answers (26 HTTP, 21 WebSocket events) byte-identical at both pins and with the new TypeScript | VERIFIED-WORKS |
| N1 | `=== null` / `!== null`: 135 sites in `GC/`, every operand comes from an explicit `null` (TypeScript function, `?? null`, `let x = null`, host result cast `T \| null`, conditional) | VERIFIED-WORKS, 0 edits |
| N2 | `=== undefined` / `!== undefined`: 27 sites in `GC/` (optional parameters, `Map.get`, `catalogItems`) | VERIFIED-WORKS |
| N3 | `== null` / `!= null`: 54 sites in `Backends/`, true for absent and null | VERIFIED-WORKS (S-64 KEEP) |
| N4 | decoded protobuf requests: an unset sub-message is a present key holding `null` (so `details !== undefined` at `Lobby.ts:1011`, `Match.ts:122/269/274` is true; harmless because a read of `null` yields `null`); scalars are their defaults, repeated fields empty arrays | unchanged by decision (no behaviour change; a later hardening to `!= null` is optional) |
| N5 | class fields without initialiser: 0 compared sites; `strictPropertyInitialization` makes a new one a compile error unless typed `\| undefined` | VERIFIED-WORKS |
| N6 | `Map.get` miss, array out of range, `pop`/`shift`, `find`: `undefined` at both pins; `arr[99] === null` flips to false, never tested | VERIFIED-WORKS |
| N7 | `in` operator (1 site, a decoded message), `typeof` of a property (10 sites), string `+` and templates of possibly absent values (3 log-only sites) | VERIFIED-WORKS |
| J1 | `JSON.stringify` of an object with an absent member leaves the member out (was `null`): 9 call sites, all literals with every key present; stored rows unchanged (`TsJson.ToText` writes `null` for `TsVoid`) | VERIFIED-WORKS |
| H1 | C# host readers: every helper tests `TsNull or TsVoid`; direct `ToNumber` of a field throws for both (text "Void" instead of "Null", asserted nowhere) | VERIFIED-WORKS |
| T1 | RT-08 `this` in object-literal methods: all 271 uses are inside class members; 0 object-literal methods, getters or setters | VERIFIED-WORKS |
| G1 | generator template `emit.mjs` typed a guard returning `null` as `Handler`; with the strict `Handler` the generated module failed tsc | fixed (`Guard`), locked by `npm run gen:test` |
| L1 | locks: `tests/vm/absent` (58 checks; 18 fail at `beae1de`, 40 pass), 3 `core` checks, `tests/contracts.ts` (`Guard`, two `@ts-expect-error`) | added |
| — | real game and a real Dota lobby (end to end) | not exercised by the implementer; the VM suites replay every `tbh` request and the notification socket |

### G5. Cycle 5 regression audit (pin beae1de)

| ID | Finding | State |
|---|---|---|
| R1 | whole-suite comparison 412297e against beae1de: the pin alone (old TypeScript) gives byte-identical output on 105 URI audit cases and VM 426/426; with the new TypeScript the VM harness runs 499 checks (426 + 64 in the new `uri` suite + 9 in `numbers`); the six `--verify-*` have the same line counts as in cycle 4 where the tree did not change (backends 159, netrelay 58, persistence 2, webapi 30, identity 55; gc-ts 108 after later GC commits); Dota smoke 119/119 | VERIFIED-WORKS |
| U1 | hand-written URL, percent and query code in `GC/` and `Backends/`: 2 files, 3 code sites (`http.ts` `percentDecode`, `http.ts` `queryParam`, `router.ts` `splitPath`); `GC/` has none | replaced |
| U2 | behaviour changes of 105 audit cases: 14 query and 16 path cases, all adversarial (bytes that are not UTF-8 become U+FFFD in the query, a leading `?` is stripped once, a malformed path escape is a 400); all query results equal Node's `URLSearchParams`; 11 distinct captured queries and every captured path are identical | locked in `tests/vm/uri` |
| U3 | `URIError` through the real host: caught in the VM it is a normal error object; uncaught out of the function the host calls it is `InvalidOperationException: URI malformed`, the request answers 500 and the server keeps running; the framework catches it where it can occur (path decoding) | documented (README) |
| U4 | `URLSearchParams` snapshots in loops | not reachable: the framework only calls `get` |
| U5 | performance: same cost on plain queries, 2.5 to 7 times faster on escapes | VERIFIED-WORKS |
| T1 | RT-29: every top-level statement in `GC/` and `Backends/` is a declaration, a `const`/`let` with an initialiser or a call; nothing was dead | VERIFIED-WORKS, 0 edits |
| T2 | RT-30: 0 duplicate class names in `GC/` and `Backends/` | VERIFIED-WORKS, 0 edits |
| N1 | RT-33: no SKYNET code compensates for the culture; the VM suites also pass under es-ES and sv-SE | VERIFIED-WORKS |
| — | real game and a real Dota lobby (end to end) | not exercised in cycle 5; the VM suites replay every `tbh` request and the smoke covers lobby, party, guild and team flows |

### G4. Cycle 4 regression audit (pin 412297e)

| ID | Finding | State |
|---|---|---|
| D1..D11 | 14 `/` and `%` sites in `GC/` and `Backends/` (no `/=` or `%=`): exactly one has two integer-class operands (`framework/jwt.ts` `text.length % 4 !== 1`, same value, carrier Int32 to Int64); the other 13 have a `number`, `any` or `bigint` operand and are untouched; `Math.floor(x / n)` is identical for positive operands, so the four `Math.floor` sites are not workarounds and stay | VERIFIED-WORKS, 0 edits to `GC/` or `Backends/` TypeScript |
| B1 | 35 bitwise sites: 19 bigint (unchanged), 7 in `ipFromUint32` (a Float64 carrier gave 127.255.255.255, now the right address), masks and byte operations unchanged | VERIFIED-WORKS, improved |
| H1 | host readers of script numbers: raw `Func<TsValue[], TsValue?>` host functions bypass the changed marshaller; `BackendArgs.Int` truncates a fraction toward zero and throws on NaN, Infinity and out-of-range; GC `ToInteger` truncates, GC `Convert.ToUInt32(ToNumber(..))` rounds half to even and throws on negative; a negative quotient into a `uint32` proto field throws where an Int32 carrier wrapped | VERIFIED-WORKS today; rule: pass whole numbers to host functions (README) |
| C1 | compile-error matrix: a quotient assigned to an `int32`/`int64` target, parameter, return or inferred integer member/element is refused; `(a / b) \| 0` and `as` casts are accepted; `let` infers `number` | none in the repo |
| R1 | whole-suite comparison 7ea6da3 against 412297e: the six `--verify-*` outputs have the same line counts (103, 159, 58, 2, 30, 55), VM harness 368 unchanged plus the 58 checks of `numbers`, Dota smoke 119/119 | VERIFIED-WORKS |
| S-70 | README trap "static integer division truncates" and its probes | DONE (cycle 4): bullet rewritten, limit bullets for RT-32..RT-34, lock suite `Backends/tests/vm/numbers` |
| S-71 | bitwise ToInt32 text and the `ipFromUint32` Float64 case | DONE (cycle 4): README bullet (a `number` operand wraps, a literal above 2^31 and an `any` operand keep 64 bits), locked in `tests/vm/numbers` |
| — | real game and a real Dota lobby (end to end) | not exercised in cycle 4; the VM suites replay every `tbh` request and the smoke covers lobby, party, guild and team flows |

### G3. Cycle 3 regression audit (pin 7ea6da3)

| ID | Finding | State |
|---|---|---|
| C1-C3 | GC module initialisation order changed (24 modules, dependency order; `main.ts` now last); 53 non-literal module-level values and the 164-entry handler table (`id:source:raw`) are identical to 8788d5c | VERIFIED-WORKS, no change |
| C4, C5 | load-time side effects in `Backends` are only `backend()` and `app.*` registrations in explicit source order; no two sibling modules share state at load | VERIFIED-WORKS; keep registration inside explicit `registerX()` calls |
| C6, C7 | link-time renames affect only same-named functions, no stack traces or logs expose names; hot reload recompiles from scratch | VERIFIED-WORKS |
| C8 | const-to-const alias across files read null at load (the S-48 reason) | fixed by RT-06 |
| C9..C13 | duplicate exported function names work; number joins of RT-16 print and compare the same; no unary minus, `~` or `++` on bigint in GC; import cycles still `TS3003`; no persisted bytecode | VERIFIED-WORKS |
| G1, G2 | top-level control flow dropped silently; same exported class name in two files gives null fields | reported as RT-29, RT-30 |
| S-65 | negative bigint: no `BigInt(-5)` in the repo, locks added in `tests/vm/data` | DONE |
| — | real game and a real Dota lobby (end to end) | not exercised in cycle 3; the VM suites replay every `tbh` request and the smoke covers lobby, party, guild and team flows |

### G2. Cycle 2 regression audit (pin 8788d5c)

| ID | Finding | State |
|---|---|---|
| A3 | A proto `int64` decoded as `FromInt64` (a `number` since GC-04) while the generated contract types it `bigint`: three fields, `revenueUsd` (two messages, `econ_gcmessages`) and `CMsgDOTALeagueNodeGroup_TeamStanding.score` (`dota.ts` ~5732, C# `TeamStanding.Score`); `=== 5n` would be false. Latent (no module reads them) | DONE: `GameCoordinatorProtoCodec.ToTsValue` returns `FromBigInt` for `long`; `--verify-gc-ts` decodes a `TeamStanding` with `Score` 5, -5 and 2^53+1 and checks the BigInt carrier |
| A1, A2, A4..A14 | uses of Int64/UInt64 carriers, bigint-keyed Map/Set, `any` division, JSON printing, host readers, bytecode | VERIFIED-WORKS, no change (details in the cycle 2 plan) |
| A15 | host `ToNumber`/`ToBool` do not accept `TsBigIntValue`; no failing case (tsc blocks it) | not changed |
| V1 | `JSON.stringify(5n)` gives `"5"` (quoted) while a `UInt64` gives `5` | verify-item: decide with the runtime side which is the contract; SKYNET creates no UInt64 |

### H. Not workarounds (audited, kept)

`router.ts:1,301` segment routing; `jwt.ts:83-92` constant-time compare; `store.*` returning null by API; `fixtures.ts` throwing `failure`; `ws.ts:546` byte size; `crypto.ts:52` copies host bytes (they alias the host buffer); GC index `for` loops (style).

### Module backlog (not runtime)

The `tbh` module answers 404 "function not found" for the backend function `inventoryV2` `stageClear` (the game shows a warning popup in gameplay). The module has no handler for it; implement it from a capture in a later module cycle.

## Cycle plan

### Cycle 1 (SKYNET side, now): use what the runtime already corrected

Scope: S-01..S-08 (pin), S-10..S-16, S-21, S-22, S-23, S-24, S-30 (host `TsRecoverableHostException` design), S-50, S-51 (verify), and every lint rule and README "TypeScript subset" line that becomes false. Run with the pin at `c7ea567` plus the local one-line net8.0 patch (RT-00) until the laptop session delivers the official fix.
Flow: designer agent writes the change plan per item; independent validator challenges it; implementer agents change the code; independent validator runs the whole Validation list. Items that need the runtime (S-13 large-integer case, anything depending on RT-04) are rewritten idiomatically but expected to fail until the runtime side delivers; they are listed as the cycle's "waiting" set.
Exit: all Validation green, `Backends/README.md` subset section and the lint config match what the runtime really supports, this file updated (state of every row).

### Cycle 2 (done): adopt the RT-04 delivery

Pin `8788d5c`; rows S-13 (leftover), S-60, S-61, S-63 DONE, S-64 KEEP, S-62 waits for RT-16; A3 fixed; README subset section updated (single `number` class, static integer division trap, `any` and bigint mixing).

### Cycle 3 (done): adopt RT-05/06, RT-16, RT-26

Pin `7ea6da3`; rows S-41, S-42, S-48, S-62 DONE, S-65 added; new `tests/vm/modules` suite and six locks in `tests/vm/data`; README module bullets corrected. S-47 (RT-11) is not part of this cycle.

### Cycle 4 (done): adopt RT-27, RT-28

Pin `412297e`; rows RT-27, RT-28 DONE, RT-32..RT-35 opened, S-70 and S-71 DONE; new `tests/vm/numbers` suite (58 checks); README division and bitwise bullets rewritten.

### Cycle 5 (done): adopt RT-07, RT-29, RT-30, RT-33

Pin `beae1de` (runtime `origin/main`); rows RT-07, RT-29, RT-30 (mitigated, RT-30b open), RT-33 (RT-33b, RT-33c open), S-40 DONE, S-46 partly DONE; `Backends/framework/http.ts` and `router.ts` use `URLSearchParams` and `decodeURIComponent` (2 files, 3 sites, no TypeScript changed in `GC/`); new `tests/vm/uri` suite (64 checks) and 9 checks in `tests/vm/numbers`; README "The TypeScript subset" updated.

### Cycle 6 (done): adopt RT-08, RT-09, RT-25, RT-36, RT-37, RT-38

Pin `8b32149` (runtime `origin/main`); rows RT-08, RT-09, RT-15 (`Record`), RT-25, RT-36, RT-37, RT-38 DONE, S-21, S-22, S-43, S-45, S-46 DONE, S-64 KEEP; 12 files of `Backends/` changed (no change in `GC/`); new `tests/vm/absent` suite (58 checks) and 3 checks in `tests/vm/core`; README "The TypeScript subset" updated; runtime gaps RT-39..RT-42 reported. Deploy order matters: the new TypeScript does not compile on the previous runtime, the pin goes first.

### Cycle 8 (done): adopt everything delivered up to 05d2809

Pin `05d2809` (runtime `origin/main`): RT-10, RT-11, RT-12, RT-13, RT-19, RT-20, RT-32, RT-39..RT-46 DONE, RT-48..RT-50 delivered (staged, pending), RT-55 opened; S-10, S-14, S-15, S-46, S-47 DONE, S-20 unblocked and kept open. Deploy order held: the pin was committed and deployed first (old TypeScript, live server restarted and checked), then the TypeScript. TypeScript: `http.ts`, `crypto.ts`, `json.ts`, `errors.ts` (comment), `eslint.config.js`, `Lobby.ts`, `Match.ts`; five new VM suites; README "The TypeScript subset" updated.

### Cycle 9 (done): adopt RT-47, RT-53, RT-57

Pin `3c9bdef` (runtime `origin/main`): RT-47, RT-53 (with RT-46 expected types), RT-57 DONE; RT-58 reported; RT-55 parts (a) and (b) still open. Deploy order held: pin committed, built, live server restarted with the old TypeScript, then the new suite landed. No TypeScript of the modules or the framework changed; one new suite, `tests/vm/logical`; README "The TypeScript subset" updated.

### Cycle 6..n (pairs of cycles, SKYNET side and runtime side)

For each group of RT items (RT-04 first, then RT-05/RT-06, RT-07, RT-08..RT-11, RT-12, RT-13..RT-17):
1. SKYNET side: an agent flow (design, validate, implement, validate) rewrites the code to the idiomatic TypeScript listed in the table, deleting the workaround and the lint rule. It is expected to fail only on the runtime items not delivered yet.
2. Runtime side (laptop session): its own agent cycle implements the feature with a reproduction test; reports commit hash, tests, behaviour changes.
3. Orchestrator: fetches `origin/main`, bumps the pin, rebuilds, runs the whole Validation list. Anything red is either a SKYNET adaptation or a new runtime gap (reported with input, expected, actual).
4. Update this file; repeat until every row is **DONE** or **KEEP**.

### Exit criterion

No row of this file is open: no workaround for a runtime limit remains in `GC/` or `Backends/`, the lint config bans nothing the runtime can do, `Backends/README.md` "The TypeScript subset" describes only real, tested limits, and the Validation list is green on the pinned runtime.

## State log

| Date | Event |
|---|---|
| 2026-12-01 | Audit written. Runtime `origin/main` c7ea567 evaluated: builds with SKYNET only after RT-00; with a temporary local patch of that one line all `--verify-*`, `npm test` (352) and the Dota smoke test (119/119) passed. RT-00 and RT-04 handed to the laptop session. |
| 2026-12-01 | Cycle 1 (SKYNET side) done. Pin `c7ea567` with the local `Convert.ToHexString(...).ToLowerInvariant()` patch in `BoundTree.cs` (not committed; removed when RT-00 is delivered). Rows DONE: S-01..S-08, S-11, S-11b, S-11c, S-12, S-13, S-15, S-16, S-21 (partly), S-22, S-23, S-24, S-30, S-50, S-51; RT-18 closed. S-10 waits for RT-19, S-14 stays for RT-20. New runtime items RT-19..RT-24. Checks: `npm test` (352 VM tests, 2 modules compiled), `gen:test` 9, `--verify-backends`, `--verify-gc-ts`, `--verify-netrelay`, `--verify-persistence`, `--verify-webapi`, `--verify-identity` pass, Dota smoke 119/119, tbh responses and WebSocket frames byte-identical to the previous tree. |
| 2026-12-01 | Cycle 1 validated by validator D with fixes: class getters/setters and `for(;;)` lint rules removed (RT-14 and S-44 narrowed, S-49 `for(;;)` done), S-02b added, module backlog note added. |
| 2026-12-01 | Cycle 2 (SKYNET side) done. Pin `8788d5c` (RT-00 closed by 1f995b2, no local patch; RT-04 delivered). Commit exists on the runtime branch `gc04-number-int64` only until the runtime side fast-forwards `main`; do not run `git submodule update --remote`. DONE: S-13, S-60, S-61, S-63, A3. S-62 waits for RT-16 (still failing, matrix recorded), S-64 KEEP. New items RT-25, RT-26 and verify-item V1. Checks: `npm test` 356 VM tests, `--verify-*` all pass, Dota smoke 119/119. |
| 2026-12-01 | Cycle 2 validated by D (one README wording fix: the literal `7 / 2` is 3, typed operands give 3.5; literal `7 / 0` faults, RT-28). RT-16 delivered by the runtime side on branch `rt16-number-literals` (9800ada, on top of 8788d5c), adopted in cycle 3 (S-62). RT-06 root cause confirmed by the runtime side (module initialisers run in alphabetical path order, not dependency order); RT-05 does not reproduce at 9800ada, SKYNET verifies by removing the wrappers; related group: same-named exports across modules, `import * as m`, `export default ident;`, imported `app` null by init order. |
| 2026-12-01 | Cycle 3 (SKYNET side) done. Pin `7ea6da3` (branch `rt05-06-module-linking` only; no `submodule update --remote`): RT-16 (9800ada), RT-26 (793d943), RT-06 and RT-05 (7ea6da3) delivered. DONE: S-41, S-42, S-48, S-62, S-65. New runtime items RT-29 (top-level control flow dropped), RT-30 (duplicate exported class names), RT-31 (literals of 2^63 or more). Checks: `npm test` 368 VM tests (356 + 6 `modules` + 6 `data`), `gen:test` 9, `--verify-*` all pass with the same line counts as before (backends 159, gc-ts 103, netrelay 58, persistence 2, webapi 30, identity 55), Dota smoke 119/119. Validated by the cycle 3 validator (README wording of the RT-16 limit, the ordering claim of the `modules` check). |
| 2026-12-01 | Cycle 4 (SKYNET side) done. Pin `412297e` (branch `rt27-28-static-division` only, one commit over `7ea6da3`; no `submodule update --remote`): RT-27 (static `/` and `%` follow JavaScript) and RT-28 (division by zero as a value, bitwise ToInt32) delivered. No TypeScript changed in `GC/` or `Backends/` (14 `/` `%` sites, 1 integer-class, 35 bitwise). DONE: S-70, S-71. New runtime items RT-32 (fractional array index), RT-33 (culture-dependent number text), RT-34 (static bigint `/ 0` not catchable), RT-35 (`uint32`/`float32` literals, `Object.is`). Checks: `npm test` 426 VM tests (368 + 58 in `numbers`), `--verify-*` all pass with the same line counts (gc-ts 103, backends 159, netrelay 58, persistence 2, webapi 30, identity 55), Dota smoke 119/119. |
| 2026-12-01 | Cycle 5 (SKYNET side) done. Pin `beae1de` (runtime `origin/main`; the earlier pin branches are merged into `main`, `git submodule update --remote` is legitimate again): RT-07 (3c512bc URI functions and `URLSearchParams`), RT-29 and RT-30 (a898f76 top-level statements, duplicate class diagnostic), RT-33 (beae1de culture-invariant numbers) delivered. `http.ts` `percentDecode`/`queryParam` and `router.ts` `splitPath` rewritten on `URLSearchParams` and `decodeURIComponent` (2 files, 3 sites), a malformed path escape is a 400; no TypeScript changed in `GC/`. DONE: S-40, S-46 (partly). Open runtime side: RT-30b, RT-33b, RT-33c. Checks: `npm test` 499 VM tests (426 + 64 `uri` + 9 `numbers`), `--verify-*` all pass (gc-ts 108, backends 159, netrelay 58, persistence 2, webapi 30, identity 55), Dota smoke 119/119. |
| 2026-12-01 | Cycle 6 (SKYNET side) done. Pin `8b32149` (runtime `origin/main`; chain `c4c4fe3` RT-09/RT-08, `3f35324` RT-36/RT-38/RT-37, `8b32149` RT-25): RT-08 (method shorthand, optional interface methods), RT-09 (awaited unions), RT-25 (an absent member reads `undefined`), RT-36 (nested generic closers), RT-37 (`Record<K, V>` tables), RT-38 (generic base arguments) delivered. The pin alone with the old TypeScript is safe (VM output byte-identical, six `--verify-*` identical); the new TypeScript does not compile on `beae1de`, so the pin was committed and deployed first. TypeScript: `Handler` and the new `Guard` type, `WsHandlers` optional methods, `textCache` single field, shorthand in `notification.ts`, lint rules for `Record`, getters and `this` narrowed, `emit.mjs` emits `Guard`; 12 files. New runtime gaps RT-39..RT-42. DONE: S-43, S-45, S-46, S-21, S-22. Checks: `npm test` 560 VM tests (499 + 58 `absent` + 3 `core`), `npm run gen:test` 9 pass, `--verify-*` all pass with the line counts of cycle 5 (gc-ts 108, backends 159, netrelay 58, persistence 2, webapi 30, identity 55), Dota smoke 119/119. The `absent` suite fails 18 of its 58 checks at the previous pin `beae1de` (40 pass): the exact RT-25 delta. |
| 2026-12-02 | Cycle 8 (SKYNET side) done. Pin `05d2809` (runtime `origin/main`; chain `8a84ed4` RT-10, `1856379`, `5e5de34` RT-11, `2a3aeca` RT-44, `10faed7` RT-45/RT-46, `98188a1` RT-48..RT-50, `1db2888` and `d1a7d61` RT-12/RT-13, `05d2809` RT-19/RT-39..RT-42). The pin alone with the old TypeScript is safe (VM output byte-identical at 560/560, ten `--verify-*` identical apart from random ids, Dota smoke 119/119, tbh differential equal); the live server was restarted on it with the old TypeScript before the new TypeScript was landed (`json.parse` bad input answers 400, no 500). DONE: S-10, S-14, S-15, S-46, S-47; S-20 unblocked, open. Open: RT-55 (`&&=`/`||=` on non-boolean, absent inner row write, null read). Checks: `npm test` 688 VM tests (560 + 22 `narrowing` + 39 `conversions` + 12 `optionalchain` + 24 `errors` + 31 `lang`), `npm run gen:test` 9 pass, `--verify-gc-ts` 109 lines PASS, `--verify-backends` OK, `VmHarness compile` 2/2, Dota smoke 119/119, tbh differential equal. Real net8.0 runtime: UNVERIFIED. |
| 2026-12-02 | Cycle 9 (SKYNET side) done. Pin `3c9bdef` (runtime `origin/main`; RT-57 `8d85bc7`, `9e63b30`, `d2aa409`, RT-47 `7287f0f`, `1929af1`, RT-53 `7223dc6`, `18d7aa6`, `3c9bdef`). The pin alone with the old TypeScript is safe (VM output byte-identical at 688/688, ten `--verify-*` identical apart from random ids, Dota smoke 119/119, tbh differential equal); the live server was restarted on it before the new suite landed. DONE: RT-47, RT-53, RT-57. Open: RT-55 (a), (b), RT-58. Checks: `npm test` 709 VM tests (688 + 21 `logical`), `npm run gen:test` 9 pass, `--verify-gc-ts` 109 lines, `--verify-backends` 160, `VmHarness compile` 2/2. Real net8.0 runtime and `GC/570` eslint: UNVERIFIED. |

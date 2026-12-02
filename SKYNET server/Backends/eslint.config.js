import js from "@eslint/js";
import path from "node:path";
import { fileURLToPath } from "node:url";
import tseslint from "typescript-eslint";

const configDirectory = path.dirname(fileURLToPath(import.meta.url));

// The embedded TypeScript runtime compiles only a subset of the language (see README.md). These rules reject the
// constructs that fail to compile or silently misbehave there.
const unsupported = [
    {
        selector: "TSEnumDeclaration",
        message: "enum: only a simple numeric enum read as Enum.Member works (no enum object); use constants."
    },
    {
        selector: "BinaryExpression[operator='instanceof']",
        message: "Failures are tagged objects (errors.ts, roadmap S-20 open): test the kind field, not instanceof."
    },
    {
        selector: "ClassDeclaration[superClass]",
        message: "Failures are tagged objects (errors.ts, roadmap S-20 open): do not add class inheritance."
    },
    { selector: "NewExpression[callee.name='TextDecoder']", message: "TextDecoder is not usable; use enc.utf8Text." },
    {
        selector: "PropertyDefinition[readonly=true]",
        message: "readonly class fields cannot be assigned in the constructor."
    },
    {
        selector: "Property[kind='get'], Property[kind='set']",
        message: "getters and setters in object literals are not supported."
    },
    {
        selector: "Property[method=true] ThisExpression",
        message:
            "this inside an object-literal method (or an arrow function in it) does not compile: the receiver is not passed yet."
    },
    { selector: "MemberExpression[property.name='substr']", message: "String#substr does not exist; use substring." },
    { selector: "Identifier[name='globalThis']", message: "globalThis does not exist." },
    { selector: "Identifier[name='setTimeout']", message: "setTimeout does not exist." },
    { selector: "Identifier[name='structuredClone']", message: "structuredClone does not exist." }
];

export default tseslint.config(
    {
        ignores: ["node_modules/**", "tools/vm-harness/**"]
    },
    js.configs.recommended,
    ...tseslint.configs.recommended,
    {
        files: ["**/*.ts"],
        languageOptions: {
            parserOptions: {
                projectService: true,
                tsconfigRootDir: configDirectory
            }
        },
        rules: {
            eqeqeq: ["error", "always", { null: "ignore" }],
            "no-restricted-syntax": ["error", ...unsupported],
            "@typescript-eslint/no-explicit-any": "error",
            "@typescript-eslint/no-unused-vars": [
                "error",
                {
                    argsIgnorePattern: "^_",
                    caughtErrorsIgnorePattern: "^_",
                    varsIgnorePattern: "^_"
                }
            ]
        }
    },
    {
        // The framework and the tests talk to untyped host values; modules should type what they can.
        files: ["framework/**/*.ts", "tests/**/*.ts"],
        rules: {
            "@typescript-eslint/no-explicit-any": "off"
        }
    },
    {
        // Type-level contract and host declarations are not runtime code.
        files: ["tests/contracts.ts", "tests/test-globals.d.ts", "runtime-globals.d.ts"],
        rules: {
            "no-restricted-syntax": "off"
        }
    },
    {
        // The suites that lock the runtime's Error classes and cross-file instanceof (RT-12) and the TypeError of null access (RT-55) have to use them.
        files: ["tests/vm/errors/**/*.ts", "tests/vm/nullish/**/*.ts", "tests/vm/iterables/**/*.ts"],
        rules: {
            "no-restricted-syntax": [
                "error",
                ...unsupported.filter((rule) => !rule.message.startsWith("Failures are tagged objects"))
            ]
        }
    }
);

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
        message: "instanceof works only on a direct new of a non-exported class; test a kind field."
    },
    {
        selector: "ClassDeclaration[superClass]",
        message: "class inheritance is not supported (extends Error only for a non-exported class)."
    },
    {
        selector: "MemberExpression[object.name='Object']",
        message:
            "Object.* is not used: Object.keys throws a TypeError on host-returned objects (use json.keys); entries, values and assign do not exist."
    },
    { selector: "NewExpression[callee.name='TextDecoder']", message: "TextDecoder is not usable; use enc.utf8Text." },
    {
        selector:
            "TSTypeReference[typeName.name='Record']:not([typeArguments.params.0.type='TSStringKeyword'][typeArguments.params.1.type='TSNumberKeyword'])",
        message: "Record<> works only as Record<string, number>; use an interface with an index signature."
    },
    {
        selector: "PropertyDefinition[readonly=true]",
        message: "readonly class fields cannot be assigned in the constructor."
    },
    { selector: "MethodDefinition[kind='get']", message: "getters are not supported." },
    { selector: "MethodDefinition[kind='set']", message: "setters are not supported." },
    { selector: "Property[kind='get']", message: "getters in object literals are not supported." },
    {
        selector: "Property[method=true]",
        message: "method shorthand in object literals is not supported; use name: () => ..."
    },
    { selector: "ForStatement[test=null]", message: "for(;;) loops are not supported; use while." },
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
    }
);

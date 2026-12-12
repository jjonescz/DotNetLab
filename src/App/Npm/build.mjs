import { build } from "vite";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = dirname(fileURLToPath(import.meta.url));
const monacoVim = resolve(root, "node_modules/monaco-vim/dist/index.mjs");
const monacoApi = resolve(root, "src/monaco-api.js");

await build({
    configFile: false,
    root,
    base: "./",
    resolve: {
        alias: [
            { find: "monaco-vim", replacement: monacoVim },
            { find: "monaco-editor/esm/vs/editor/editor.api", replacement: monacoApi },
        ],
    },
    build: {
        outDir: resolve(root, "..", "wwwroot", "js", "bundle"),
        emptyOutDir: true,
        assetsInlineLimit: 0,
        modulePreload: { polyfill: false },
        rolldownOptions: {
            input: resolve(root, "src/app.js"),
            preserveEntrySignatures: "strict",
            output: {
                entryFileNames: "jslib.js",
                chunkFileNames: "assets/[name].js",
                assetFileNames: "assets/[name][extname]",
            },
        },
    },
});

import { build } from "vite";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const root = dirname(fileURLToPath(import.meta.url));

await build({
    configFile: false,
    root,
    base: "./",
    build: {
        outDir: resolve(root, "..", "wwwroot", "js", "bundle"),
        emptyOutDir: true,
        assetsInlineLimit: 0,
        modulePreload: false,
        rolldownOptions: {
            input: resolve(root, "src/wasm.ts"),
            preserveEntrySignatures: "strict",
            output: {
                entryFileNames: "jslib.js",
                chunkFileNames: "assets/[name].js",
                assetFileNames: "assets/[name][extname]",
            },
        },
    },
});

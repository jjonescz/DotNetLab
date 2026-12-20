import { build } from "vite";
import { constants, existsSync } from "node:fs";
import { copyFile, mkdir, rename, rm, writeFile } from "node:fs/promises";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { createKernel, directBackend, fetchDistro } from "unkernel/node";

const root = dirname(fileURLToPath(import.meta.url));
const outDir = resolve(root, "..", "wwwroot", "js", "bundle");

const [, libsTarGzPath] = await Promise.all([
    build({
        configFile: false,
        root,
        base: "./",
        plugins: [{
            name: "worker-safe-bundle",
            configResolved(config) {
                // Avoid Vite using DOM APIs since this bundle can run in a worker context.
                config.isWorker = true;
            },
        }],
        build: {
            outDir,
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
    }),
    ensureAlpineLibsTarGz(),
]);

const assetsDir = resolve(outDir, "assets");
await mkdir(assetsDir, { recursive: true });
await copyFile(libsTarGzPath, resolve(assetsDir, "libs.tar.gz"), constants.COPYFILE_FICLONE);

async function ensureAlpineLibsTarGz() {
    const distroPath = await fetchDistro("alpine");
    const cachedTarGz = resolve(dirname(distroPath), "dnlab-alpine-libs-v1.tar.gz");
    if (existsSync(cachedTarGz)) {
        return cachedTarGz;
    }

    const vm = await createKernel({
        distro: distroPath,
        net: directBackend(),
    });
    try {
        const install = await vm.exec("sudo", ["apk", "add", "--no-cache", "libstdc++"]);
        if (install.exitCode !== 0) {
            throw new Error(`apk add libstdc++ failed (${install.exitCode}): ${install.stderr}`);
        }

        const tar = await vm.exec(
            "sh",
            [
                "-c",
                "set -euo pipefail && tar -cf - lib/ld-musl-aarch64.so.1 lib/libc.musl-aarch64.so.1 usr/lib/libgcc_s.so.1* usr/lib/libstdc++.so.6* | gzip -9",
            ],
            { cwd: "/", encoding: "buffer" },
        );
        if (tar.exitCode !== 0) {
            throw new Error(`Creating libs.tar.gz failed (${tar.exitCode}): ${new TextDecoder().decode(tar.stderr)}`);
        }

        const tempPath = `${cachedTarGz}.tmp-${process.pid}`;
        try {
            await writeFile(tempPath, tar.stdout);
            await rename(tempPath, cachedTarGz);
        } finally {
            await rm(tempPath, { force: true });
        }

        return cachedTarGz;
    } finally {
        vm.stop();
    }
}

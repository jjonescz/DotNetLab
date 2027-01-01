import { createKernel, ExecResult, type KernelInstance } from 'unkernel/web';
import type { IMemoryView } from '../../wwwroot/dotnet';

let vmPromise: Promise<KernelInstance> | undefined;
const stagedFiles = new Map<string, Promise<string>>();
const addedFiles = new Set<string>();

export async function addFile(file: string, content: IMemoryView): Promise<string> {
    try {
        const byteLength = content.byteLength;
        const vm = await getOrCreateVm();
        const shm = await vm.shm!.create(file, byteLength, { mode: 0o644 });
        addedFiles.add(file);
        try {
            let offset = 0;
            for (const view of shm.views(0, byteLength)) {
                const end = offset + view.byteLength;
                if (end === byteLength) {
                    content.copyTo(view, offset);
                } else {
                    view.set(content.slice(offset, end) as Uint8Array);
                }
                offset = end;
            }
        } finally {
            await shm.close();
        }
        return `/dev/shm/${file}`;
    } finally {
        content.dispose();
    }
}

export async function removeAddedFiles(): Promise<void> {
    const vm = await getOrCreateVm();
    for (const file of addedFiles) {
        try {
            await vm.exec('rm', ['-f', `/dev/shm/${file}`]);
        } catch {
            // Ignore errors
        }
    }
    addedFiles.clear();
}

export async function deleteFile(file: string): Promise<void> {
    const vm = await getOrCreateVm();
    try {
        await vm.exec('rm', ['-f', file]);
    } catch {
        // Ignore errors
    }
}

export async function readFile(file: string): Promise<string> {
    const vm = await getOrCreateVm();
    const result = await vm.exec('cat', [file]);
    if (result.exitCode !== 0) {
        throw new Error(`Failed to read '${file}': ${result.stderr}`);
    }
    return result.stdout;
}

export async function runCommand(
    file: string,
    args?: readonly string[],
    files: readonly string[] = [],
    exactUncompressedByteLengths: readonly number[] = [],
): Promise<ExecResult<string>> {
    if (files.length !== exactUncompressedByteLengths.length) {
        throw new Error(
            `Failed to stage '${file}': expected one file size per bundled file, ` +
            `received ${exactUncompressedByteLengths.length} for ${files.length} files`,
        );
    }

    const staged = files.length === 0 ? [file] : files;
    const mainFileIndex = staged.indexOf(file);
    if (mainFileIndex < 0) {
        throw new Error(`Failed to stage '${file}': the executable was not included in its bundled files`);
    }

    const guestPathsPromise = Promise.all(staged.map((stagedFile, index) =>
        ensureFile(stagedFile, { exactUncompressedByteLength: exactUncompressedByteLengths[index] })));
    const [vm, guestPaths] = await Promise.all([
        getOrCreateVm(),
        guestPathsPromise,
    ]);
    const guestPath = guestPaths[mainFileIndex];
    if (exactUncompressedByteLengths[mainFileIndex] === undefined) {
        return await vm.exec(guestPath, args);
    }

    const nativeLibraries = guestPaths.filter(path => path.endsWith('.so'));
    if (nativeLibraries.length > 0) {
        const copy = await vm.exec('cp', ['-f', ...nativeLibraries, '/lib/']);
        if (copy.exitCode !== 0) {
            throw new Error(`Failed to install bundled native libraries: ${copy.stderr}`);
        }
    }

    // Direct exec returns ETXTBSY for host-backed shared-memory files.
    return await vm.exec('/lib/ld-musl-aarch64.so.1', [guestPath, ...(args ?? [])]);
}

function getOrCreateVm(): Promise<KernelInstance> {
    return (vmPromise ??= initVm().catch((err) => {
        vmPromise = undefined;
        throw err;
    }));
}

async function initVm(): Promise<KernelInstance> {
    // libs.tar.gz is built in build.mjs and contains musl + libgcc_s + libstdc++ from Alpine.
    const libsUrl = new URL(/* @vite-ignore */ './assets/libs.tar.gz', import.meta.url).href;
    const kernelPromise = createKernel({ shm: true });
    try {
        const [vm, response] = await Promise.all([kernelPromise, fetch(libsUrl)]);

        if (!response.ok || !response.body) {
            throw new Error(`Failed to fetch '${libsUrl}': ${response.status} ${response.statusText}`);
        }

        if (response.headers.get('content-type')?.startsWith('text/html')) {
            throw new Error(`Failed to fetch '${libsUrl}': received HTML content`);
        }

        const contentEncoding = response.headers.get('content-encoding')?.toLowerCase();
        const isDecompressed = contentEncoding?.split(',').some((v) => v.trim() === 'gzip');
        const tarStream = isDecompressed
            ? response.body
            : response.body.pipeThrough(new DecompressionStream('gzip'));

        await pipeToCommand(
            vm,
            tarStream,
            'tar',
            ['-xf', '-', '-C', '/'],
            'Failed to unpack runtime libraries',
        );

        return vm;
    } catch (error) {
        try {
            const vm = await kernelPromise;
            await vm.stop();
        } catch {
            // Preserve the initialization error.
        }
        throw error;
    }
}

function ensureFile(file: string, options: StageFileOptions = {}): Promise<string> {
    let staged = stagedFiles.get(file);
    if (!staged) {
        staged = stageFile(file, options).catch((err) => {
            stagedFiles.delete(file);
            throw err;
        });
        stagedFiles.set(file, staged);
    }
    return staged;
}

type StageFileOptions = Readonly<Partial<{ exactUncompressedByteLength: number }>>;

async function stageFile(file: string, options: StageFileOptions = {}): Promise<string> {
    const url = new URL(/* @vite-ignore */ `../../${encodeURIComponent(file)}`, import.meta.url);
    const [vm, response] = await Promise.all([
        getOrCreateVm(),
        fetch(url),
    ]);

    if (!response.ok || !response.body) {
        throw new Error(`Failed to fetch '${url}': ${response.status} ${response.statusText}`);
    }

    if (response.headers.get('content-type')?.startsWith('text/html')) {
        throw new Error(`Failed to fetch '${url}': received HTML content`);
    }

    const guestPath = `/dev/shm/${file}`;

    if (options.exactUncompressedByteLength !== undefined) {
        const shmFile = await vm.shm!.create(file, options.exactUncompressedByteLength, { mode: 0o755 });
        let offset = 0;
        try {
            for await (const chunk of response.body) {
                await shmFile.write(offset, chunk);
                offset += chunk.byteLength;
            }
        } finally {
            await shmFile.close();
        }

        if (offset !== options.exactUncompressedByteLength) {
            throw new Error(
                `Failed to stage '${file}': expected ${options.exactUncompressedByteLength} bytes, received ${offset}`,
            );
        }

        return guestPath;
    }

    await pipeToCommand(
        vm,
        response.body,
        'sh',
        ['-c', 'cat > "$1" && chmod 0755 "$1"', 'sh', guestPath],
        `Failed to stage '${file}'`,
    );

    return guestPath;
}

async function pipeToCommand(
    vm: KernelInstance,
    stream: ReadableStream<Uint8Array>,
    file: string,
    args: readonly string[],
    errorPrefix: string,
): Promise<void> {
    const proc = await vm.spawn(file, args, { pty: false });
    proc.stdout.cancel(); // required by unkernel when stdout isn't read
    const stderrPromise = new Response(proc.stderr).text();

    const [, ended] = await Promise.all([
        stream.pipeTo(proc.stdin).catch((err) => {
            if ((err as { code?: string })?.code !== 'EPIPE') {
                throw err;
            }
        }),
        proc.ended,
    ]);

    if (ended.type !== 'exit' || ended.code !== 0) {
        throw new Error(`${errorPrefix} (${ended.type}): ${await stderrPromise}`);
    }
}

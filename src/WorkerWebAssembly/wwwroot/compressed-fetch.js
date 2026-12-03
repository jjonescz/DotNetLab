// Cloudflare Pages hosts the precompressed files but does not negotiate them for Blazor.
const originalFetch = globalThis.fetch;
const compressedIntegrityByHash = loadCompressedIntegrity();

globalThis.fetch = async function (input, init) {
    const request = new Request(input, init);
    const url = new URL(request.url);

    if (request.method !== 'GET' ||
        url.origin !== globalThis.location?.origin ||
        !url.pathname.startsWith('/_framework/') ||
        !url.pathname.endsWith('.wasm')) {
        return originalFetch(request);
    }

    url.pathname += '.gz';

    const compressedIntegrity = request.integrity
        ? await getCompressedIntegrity(request.integrity)
        : '';
    if (request.integrity && !compressedIntegrity) {
        return originalFetch(request);
    }

    let response;
    try {
        response = await originalFetch(new Request(url, {
            cache: request.cache,
            credentials: request.credentials,
            headers: request.headers,
            integrity: request.integrity ? `${compressedIntegrity} ${request.integrity}` : '',
            method: request.method,
            mode: request.mode,
            redirect: request.redirect,
            referrer: request.referrer,
            referrerPolicy: request.referrerPolicy,
            signal: request.signal,
        }));
    }
    catch (error) {
        if (request.signal.aborted || error?.name === 'AbortError') {
            throw error;
        }

        console.warn(`Failed to fetch compressed WASM '${url}', retrying original request.`, error);
        return originalFetch(request);
    }

    if (!response.ok) {
        console.warn(`Compressed WASM '${url}' returned ${response.status}; retrying original request.`);
        return originalFetch(request);
    }

    if (response.body === null) {
        throw new Error('Compressed WASM response has no body.');
    }

    // Fetch transparently decodes Content-Encoding responses.
    // Otherwise the .gz bytes need local decompression.
    const contentEncoding = response.headers.get('content-encoding')?.toLowerCase();
    const isDecodedWasm = response.headers.get('x-dotnetlab-wasm-encoding') === 'identity' ||
        contentEncoding?.split(',').some(value => value.trim() === 'gzip');
    const wasmStream = isDecodedWasm
        ? response.body
        : response.body.pipeThrough(new DecompressionStream('gzip'));

    const headers = new Headers(response.headers);
    headers.delete('content-encoding');
    headers.delete('content-length');
    headers.set('content-type', 'application/wasm');
    return new Response(wasmStream, {
        headers,
        status: response.status,
        statusText: response.statusText,
    });
};

async function getCompressedIntegrity(integrity) {
    if (!integrity) {
        return null;
    }

    const map = await compressedIntegrityByHash;
    for (const hash of integrity.split(/\s+/)) {
        const compressedHash = map.get(hash);
        if (compressedHash) {
            return compressedHash;
        }
    }

    return null;
}

async function loadCompressedIntegrity() {
    try {
        const response = await originalFetch('/service-worker-assets.js');
        if (!response.ok) {
            console.warn(`Could not load compressed WASM integrity manifest: ${response.status}.`);
            return new Map();
        }

        const text = await response.text();
        const start = text.indexOf('{');
        const end = text.lastIndexOf(';');
        const manifest = JSON.parse(text.slice(start, end));
        return new Map(manifest.assets
            .filter(asset => asset.compressedHash)
            .map(asset => [asset.hash, asset.compressedHash]));
    }
    catch (error) {
        console.warn('Could not load compressed WASM integrity manifest.', error);
        return new Map();
    }
}

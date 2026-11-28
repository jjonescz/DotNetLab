// Cloudflare Pages hosts the precompressed files but does not negotiate them for Blazor.
const originalFetch = globalThis.fetch;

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
    let response;
    try {
        response = await originalFetch(new Request(url, {
            cache: request.cache,
            credentials: request.credentials,
            headers: request.headers,
            integrity: '',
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

        return originalFetch(request);
    }

    if (!response.ok) {
        return originalFetch(request);
    }

    if (response.body === null) {
        throw new Error('Compressed WASM response has no body.');
    }

    const responseBytes = new Uint8Array(await response.arrayBuffer());
    const isGzip = responseBytes.length >= 2 &&
        responseBytes[0] === 0x1f &&
        responseBytes[1] === 0x8b;
    const wasmBytes = isGzip
        ? await new Response(
            new Blob([responseBytes]).stream().pipeThrough(new DecompressionStream('gzip'))
        ).arrayBuffer()
        : responseBytes.buffer;
    await verifyIntegrity(wasmBytes, request.integrity);

    const headers = new Headers(response.headers);
    headers.delete('content-encoding');
    headers.delete('content-length');
    headers.set('content-type', 'application/wasm');
    return new Response(wasmBytes, {
        headers,
        status: response.status,
        statusText: response.statusText,
    });
};

async function verifyIntegrity(data, integrity) {
    if (!integrity) {
        return;
    }

    const algorithms = [
        ['sha512', 'SHA-512'],
        ['sha384', 'SHA-384'],
        ['sha256', 'SHA-256'],
    ];
    for (const [prefix, algorithm] of algorithms) {
        const hashes = integrity
            .split(/\s+/)
            .filter(value => value.startsWith(prefix + '-'))
            .map(value => value.slice(prefix.length + 1));
        if (hashes.length === 0) {
            continue;
        }

        const digest = await crypto.subtle.digest(algorithm, data);
        const bytes = new Uint8Array(digest);
        let binary = '';
        for (const byte of bytes) {
            binary += String.fromCharCode(byte);
        }

        const encodedDigest = btoa(binary);
        if (hashes.includes(encodedDigest)) {
            return;
        }

        throw new Error('Decompressed WASM integrity check failed.');
    }

    throw new Error('Decompressed WASM integrity check failed.');
}

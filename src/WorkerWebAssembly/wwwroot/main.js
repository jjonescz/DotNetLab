import './compressed-fetch.js';

/** @type {import('../../WebAssembly/wwwroot/dotnet').ModuleAPI} */
import { dotnet as dn } from '../../_framework/dotnet.js';
import * as interop from './interop.js';
import * as FileSystem from '../../js/FileSystem.js';

// Extract arguments from URL of the script.
const args = [...new URLSearchParams(self.location.search).entries()].filter(([k, _]) => k === 'arg').map(([_, v]) => v);

/** @type {import('../../WebAssembly/wwwroot/dotnet').DotnetHostBuilder} */
const dotnet = dn;

const instance = await dotnet
    .withConfig({
        runtimeConfig: {
            runtimeOptions: {
                configProperties: {
                    // Show full exception messages in the Run tab.
                    'System.Resources.UseSystemResourceKeys': false,
                },
            },
        },
    })
    .withApplicationArguments(...args)
    .create();

instance.setModuleImports('worker-imports.js', {
    registerOnMessage: (handler) => self.addEventListener('message', (ev) => {
        if (ev.data?.type === 'init-ports') {
            /** @type {Record<string, MessagePort>} */
            const { side } = ev.data.ports;
            side.onmessage = (ev) => {
                if (ev.data?.type === 'collect-gc-dump') {
                    handleCollectGcDump(side);
                } else {
                    console.error('Unrecognized side message', ev);
                }
            };
            side.start();
        } else if (ev.data?.type === 'transfer-directory') {
            FileSystem.setDirectory(ev.data.directoryId, ev.data.directory);
        } else if (ev.data?.type === 'release-directory') {
            FileSystem.releaseDirectory(ev.data.directoryId);
        } else {
            handler(ev.data ?? '');
        }
    }),
    postMessage: (message) => self.postMessage(message),
});

instance.setModuleImports('worker-interop.js', interop);

const getLib = async () => await import('./js/bundle/jslib.js');

instance.setModuleImports('worker-wasm.js', {
    addFile: async (...args) => (await getLib()).addFile(...args),
    removeAddedFiles: async (...args) => (await getLib()).removeAddedFiles(...args),
    runCommand: async (...args) => (await getLib()).runCommand(...args),
});

await instance.runMainAndExit('DotNetLab.WorkerWebAssembly.wasm');

/**
 * @param {MessagePort} port
 */
async function handleCollectGcDump(port) {
    const result = await instance.collectGcDump({ skipDownload: true });
    port.postMessage({ type: 'collect-gc-dump', result });
}

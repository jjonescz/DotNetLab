import { createKernel, type KernelInstance } from 'unkernel/web';

let _vm: KernelInstance | undefined;

async function getOrCreateVm(): Promise<KernelInstance> {
    if (_vm === undefined) {
        _vm = await createKernel();
    }

    return _vm;
}

export async function run(): Promise<string> {
    const vm = await getOrCreateVm();
    let output = '';
    vm.onOutput((bytes) => {
        output += new TextDecoder().decode(bytes);
    });
    vm.write("uname -a; poweroff\n");
    await vm.exited;
    return output;
}

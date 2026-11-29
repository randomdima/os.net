// Prints the layouts of the JIT-EE structures os.net mirrors in C# (src/Kernel/Runtime/Jit/JitInterop.cs),
// compiled against the pinned dotnet/runtime headers. Run: 2-runtime/code/tools/jit-layout/probe.sh
#include "jitpch.h"
#include <stdio.h>
#include <string.h>
#undef printf   // jitpch.h routes printf to the JIT's own logger

#define FIELD(type, field) printf("%-40s %4zu\n", #type "." #field, offsetof(type, field))
#define SIZE(type) printf("%-40s %4zu\n", "sizeof(" #type ")", sizeof(type))
#define VALUE(name) printf("%-40s %4lld\n", #name, (long long)(name))

int main()
{
    SIZE(CORINFO_SIG_INST); FIELD(CORINFO_SIG_INST, classInstCount); FIELD(CORINFO_SIG_INST, classInst);
    FIELD(CORINFO_SIG_INST, methInstCount); FIELD(CORINFO_SIG_INST, methInst);

    SIZE(CORINFO_SIG_INFO); FIELD(CORINFO_SIG_INFO, callConv); FIELD(CORINFO_SIG_INFO, retTypeClass); FIELD(CORINFO_SIG_INFO, retTypeSigClass); FIELD(CORINFO_SIG_INFO, sigInst);
    FIELD(CORINFO_SIG_INFO, args); FIELD(CORINFO_SIG_INFO, pSig); FIELD(CORINFO_SIG_INFO, cbSig);
    FIELD(CORINFO_SIG_INFO, methodSignature); FIELD(CORINFO_SIG_INFO, scope); FIELD(CORINFO_SIG_INFO, token);
    {
        // Bitfields: report the byte offset and shift of each by setting it alone.
        CORINFO_SIG_INFO sig; memset(&sig, 0, sizeof sig); sig.numArgs = 0xFFFF;
        uint32_t word; memcpy(&word, (char*)&sig + 24, 4);
        printf("%-40s %#10x\n", "CORINFO_SIG_INFO.numArgs@24 mask", word);
        memset(&sig, 0, sizeof sig); sig.retType = (CorInfoType)0xFF; memcpy(&word, (char*)&sig + 24, 4);
        printf("%-40s %#10x\n", "CORINFO_SIG_INFO.retType@24 mask", word);
    }

    SIZE(CORINFO_METHOD_INFO); FIELD(CORINFO_METHOD_INFO, ftn); FIELD(CORINFO_METHOD_INFO, scope);
    FIELD(CORINFO_METHOD_INFO, ILCode); FIELD(CORINFO_METHOD_INFO, ILCodeSize); FIELD(CORINFO_METHOD_INFO, maxStack);
    FIELD(CORINFO_METHOD_INFO, EHcount); FIELD(CORINFO_METHOD_INFO, options); FIELD(CORINFO_METHOD_INFO, regionKind);
    FIELD(CORINFO_METHOD_INFO, args); FIELD(CORINFO_METHOD_INFO, locals);

    SIZE(CORINFO_EE_INFO); FIELD(CORINFO_EE_INFO, offsetOfThreadFrame); FIELD(CORINFO_EE_INFO, sizeOfReversePInvokeFrame);
    FIELD(CORINFO_EE_INFO, osPageSize); FIELD(CORINFO_EE_INFO, maxUncheckedOffsetForNullObject);
    FIELD(CORINFO_EE_INFO, targetAbi); FIELD(CORINFO_EE_INFO, osType);

    SIZE(CORJIT_FLAGS); SIZE(AllocMemChunk); FIELD(AllocMemChunk, alignment); FIELD(AllocMemChunk, size);
    FIELD(AllocMemChunk, flags); FIELD(AllocMemChunk, block); FIELD(AllocMemChunk, blockRW);
    SIZE(AllocMemArgs); FIELD(AllocMemArgs, chunks); FIELD(AllocMemArgs, chunksCount); FIELD(AllocMemArgs, xcptnsCount);

    VALUE(CORINFO_NATIVEAOT_ABI); VALUE(CORINFO_UNIX); VALUE(CORINFO_TYPE_INT); VALUE(CORINFO_TYPE_LONG);
    VALUE(CORINFO_TYPE_VOID); VALUE(CORINFO_CALLCONV_DEFAULT); VALUE(CORINFO_FLG_STATIC); VALUE(CORINFO_FLG_FINAL);
    VALUE(IMAGE_FILE_MACHINE_AMD64); VALUE(CORJIT_OK); VALUE(CORJIT_FLAGS::CORJIT_FLAG_SPEED_OPT);
    VALUE(CORJIT_ALLOCMEM_HOT_CODE); VALUE(CORJIT_ALLOCMEM_READONLY_DATA);
    VALUE(CorInfoReloc::NONE); VALUE(CorInfoReloc::RELATIVE32); VALUE(CorInfoReloc::DIRECT);
    return 0;
}

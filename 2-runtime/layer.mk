# 2-runtime's build: the image (OsNet.Kernel over OsNet.Nucleus, RyuJIT and libm, the export table, the link), the
# app world's framework list, reflection metadata, and the engine's IL test fixtures. Included by the root Makefile.

CS_SOURCES := $(shell find 1-boot 2-runtime -name '*.cs' -o -name '*.csproj' -o -name '*.props') Directory.Build.props global.json

$(KERNEL_OBJ): $(CS_SOURCES) $(RUNTIME_SRC)/.complete
	dotnet publish 2-runtime/OsNet.Kernel.csproj -c $(CONFIG) -o $(BUILD)/kernel-publish --nologo -v q

# RyuJIT and its native support, from the pinned dotnet/runtime sources (2-runtime/code/jit-native/README.md).
JIT_LIB     := $(BUILD)/native/libosnet-jit.a

$(JIT_LIB): $(RUNTIME_SRC)/.complete 2-runtime/code/jit-native/build-native-jit.sh $(wildcard 2-runtime/code/jit-native/*)
	2-runtime/code/jit-native/build-native-jit.sh $(RUNTIME_SRC) $(BUILD)/native

# musl's libm (MIT): the C math functions for RyuJIT's constant folding and app CoreLib's Math imports.
MUSL_SRC := $(BUILD)/deps/musl
LIBM_LIB := $(BUILD)/native/libosnet-m.a

$(MUSL_SRC)/.complete: 2-runtime/code/jit-native/fetch-musl.sh
	2-runtime/code/jit-native/fetch-musl.sh $(MUSL_SRC)

$(LIBM_LIB): $(MUSL_SRC)/.complete 2-runtime/code/jit-native/build-libm.sh
	2-runtime/code/jit-native/build-libm.sh $(MUSL_SRC) $(BUILD)/native

# The kernel's exported functions by name, for binding JIT-compiled app code to the kernel.
EXPORTS_OBJ := $(OUT)/exports.o

$(EXPORTS_OBJ): $(ENTRY_OBJ) $(KERNEL_OBJ) $(LIBM_LIB) 2-runtime/abi/exports/gen-export-table.sh
	2-runtime/abi/exports/gen-export-table.sh $(OUT)/exports.S $(ENTRY_OBJ) $(KERNEL_OBJ) $(LIBM_LIB)
	clang --target=x86_64-elf -c $(OUT)/exports.S -o $@

$(KERNEL_ELF): $(ENTRY_OBJ) $(KERNEL_OBJ) $(EXPORTS_OBJ) $(JIT_LIB) $(GC_LIB) $(LIBM_LIB) 1-boot/machine/boot/linker.ld
	ld.lld -T 1-boot/machine/boot/linker.ld -nostdlib -static --no-pie -z max-page-size=0x1000 --build-id=sha1 \
	       -Map=$(OUT)/kernel.map -o $@ $(ENTRY_OBJ) $(KERNEL_OBJ) $(EXPORTS_OBJ) $(JIT_LIB) $(GC_LIB) $(LIBM_LIB)

# IL apps for the ramdisk (Limine modules): plain IL assemblies, built by the stock SDK.
SMOKE_DLL   := $(BUILD)/bin/Smoke/$(CONFIG)/net11.0/smoke.dll
OBJECTS_DLL := $(BUILD)/bin/Objects/$(CONFIG)/net11.0/objects.dll
HELLO_DLL   := $(BUILD)/bin/Hello/$(CONFIG)/net11.0/hello.dll
THREADS_DLL := $(BUILD)/bin/Threads/$(CONFIG)/net11.0/threads.dll
TASKS_DLL   := $(BUILD)/bin/Tasks/$(CONFIG)/net11.0/tasks.dll
FAULT_DLL   := $(BUILD)/bin/Fault/$(CONFIG)/net11.0/fault.dll

PRIMES_DLL  := $(BUILD)/bin/Primes/$(CONFIG)/net11.0/primes.dll

MISSING_DLL := $(BUILD)/bin/Missing/$(CONFIG)/net11.0/missing.dll

SCHEDBENCH_DLL := $(BUILD)/bin/SchedBench/$(CONFIG)/net11.0/schedbench.dll
RUNTIMEBENCH_DLL := $(BUILD)/bin/RuntimeBench/$(CONFIG)/net11.0/runtimebench.dll
LEAKY_DLL   := $(BUILD)/bin/Leaky/$(CONFIG)/net11.0/leaky.dll
CHURN_DLL   := $(BUILD)/bin/Churn/$(CONFIG)/net11.0/churn.dll
JSON_DLL    := $(BUILD)/bin/Json/$(CONFIG)/net11.0/json.dll
DERIVED_DLL := $(BUILD)/bin/Derived/$(CONFIG)/net11.0/derived.dll

# os.net's replacement of the framework's stack-trace metadata, by name (OS-Plan.md D6).
OSNET_STACKTRACE_DLL := $(BUILD)/bin/System.Private.StackTraceMetadata/$(CONFIG)/net11.0/System.Private.StackTraceMetadata.dll

# The app world's framework: NativeAOT's CoreLib and facades as IL, from the runtime pack the kernel build restores
# (OS-Plan.md D4: each app domain loads its own CoreLib).
NUGET_PACKAGES  ?= $(HOME)/.nuget/packages
FRAMEWORK_PACK  := $(NUGET_PACKAGES)/microsoft.netcore.app.runtime.nativeaot.linux-x64/$(RUNTIME_VERSION)/runtimes/linux-x64
# Framework assemblies for apps: every small one (facades into CoreLib, about 3 MiB in all), plus larger
# implementation assemblies apps commonly use. os.net's own replacements (OSNET_FRAMEWORK) override by name.
FRAMEWORK_LIBS  := System.Collections System.Collections.Concurrent System.Linq System.Runtime.InteropServices \
                   System.Private.Uri System.Runtime.Numerics System.Collections.Immutable System.Text.RegularExpressions \
                   System.Net.Primitives System.Net.Sockets System.Diagnostics.DiagnosticSource System.Net.NameResolution \
                   System.Net.Http System.Net.Security System.Threading.Channels System.Net.NetworkInformation \
                   System.Security.Cryptography System.IO.Compression System.Formats.Asn1 System.Net.Quic \
                   System.Reflection.Metadata System.Text.Encoding.CodePages System.Linq.Expressions System.Reflection.Emit \
                   System.Private.Xml System.Private.Xml.Linq System.Text.Json System.Text.Encodings.Web System.IO.Pipelines System.Console \
                   System.Net.WebSockets System.ComponentModel.TypeConverter System.ComponentModel.Annotations System.Diagnostics.Process \
                   System.Drawing.Primitives System.Runtime.Serialization.Formatters
# Microsoft.Extensions abstractions (dependency injection, options, logging, hosting) are part of the core
# framework in .NET 11; ASP.NET Core builds on them.
# NativeAOT's private libraries (CoreLib and the reflection stack) come from the pack's native/ directory.
FRAMEWORK_PRIVATE := System.Private.CoreLib System.Private.TypeLoader System.Private.Reflection.Execution
# The list is computed after the kernel publish has restored the pack (on a clean NuGet cache it does not exist when
# the Makefile is parsed), and rewritten only when it changes. Recipes read it with $$(cat $(FRAMEWORK_LIST)).
FRAMEWORK_LIST  := $(BUILD)/framework.list

$(FRAMEWORK_LIST): $(KERNEL_OBJ) $(BUILD_FILES_STAMP)
	@{ for lib in $(FRAMEWORK_PRIVATE); do echo $(FRAMEWORK_PACK)/native/$$lib.dll; done; \
	   { find $(FRAMEWORK_PACK)/lib/net11.0 -name '*.dll' -size -64k; \
	     ls $(FRAMEWORK_PACK)/lib/net11.0/Microsoft.Extensions.*.dll; \
	     for lib in $(FRAMEWORK_LIBS); do echo $(FRAMEWORK_PACK)/lib/net11.0/$$lib.dll; done; } | LC_ALL=C sort -u; } > $@.new
	@cmp -s $@.new $@ && rm $@.new || mv $@.new $@

# Reflection metadata for every assembly in the image (and the data disk's apps), built on the host as ILC builds it into a NativeAOT app
# (2-runtime/types/tools/MetadataGen); the kernel serves it to the app world (2-runtime/types/reflection/AppReflection.cs).
METADATA_GEN   := $(BUILD)/bin/MetadataGen/$(CONFIG)/net11.0/metadata-gen.dll

$(METADATA_GEN): $(RUNTIME_SRC)/.complete $(wildcard 2-runtime/types/tools/MetadataGen/*.cs 2-runtime/types/tools/MetadataGen/*.csproj) $(shell find 2-runtime/types/upstream/OsNet.TypeSystem 2-runtime/types/upstream/OsNet.MetadataTransform -name '*.cs' -o -name '*.csproj' -o -name '*.props')
	dotnet build 2-runtime/types/tools/MetadataGen -c $(CONFIG) --nologo -v q

$(SMOKE_DLL): $(wildcard 2-runtime/common/tests/apps/Smoke/*.cs 2-runtime/common/tests/apps/Smoke/*.csproj)
	dotnet build 2-runtime/common/tests/apps/Smoke -c $(CONFIG) --nologo -v q

$(OBJECTS_DLL): $(wildcard 2-runtime/code/tests/apps/Objects/*.cs 2-runtime/code/tests/apps/Objects/*.csproj)
	dotnet build 2-runtime/code/tests/apps/Objects -c $(CONFIG) --nologo -v q

$(HELLO_DLL): $(wildcard 2-runtime/common/tests/apps/Hello/*.cs 2-runtime/common/tests/apps/Hello/*.csproj)
	dotnet build 2-runtime/common/tests/apps/Hello -c $(CONFIG) --nologo -v q

$(THREADS_DLL): $(wildcard 2-runtime/threading/tests/apps/Threads/*.cs 2-runtime/threading/tests/apps/Threads/*.csproj)
	dotnet build 2-runtime/threading/tests/apps/Threads -c $(CONFIG) --nologo -v q

$(TASKS_DLL): $(wildcard 2-runtime/threading/tests/apps/Tasks/*.cs 2-runtime/threading/tests/apps/Tasks/*.csproj)
	dotnet build 2-runtime/threading/tests/apps/Tasks -c $(CONFIG) --nologo -v q

$(FAULT_DLL): $(wildcard 2-runtime/code/tests/apps/Fault/*.cs 2-runtime/code/tests/apps/Fault/*.csproj)
	dotnet build 2-runtime/code/tests/apps/Fault -c $(CONFIG) --nologo -v q

# Its dependency missinglib.dll is deliberately left out of the image.
$(MISSING_DLL): $(wildcard 2-runtime/contexts/tests/apps/Missing/*.cs 2-runtime/contexts/tests/apps/Missing/*.csproj 2-runtime/contexts/tests/apps/MissingLib/*)
	dotnet build 2-runtime/contexts/tests/apps/Missing -c $(CONFIG) --nologo -v q

$(PRIMES_DLL): $(wildcard 2-runtime/common/tests/apps/Primes/*.cs 2-runtime/common/tests/apps/Primes/*.csproj)
	dotnet build 2-runtime/common/tests/apps/Primes -c $(CONFIG) --nologo -v q

$(SCHEDBENCH_DLL): $(wildcard 2-runtime/threading/tests/apps/SchedBench/*.cs 2-runtime/threading/tests/apps/SchedBench/*.csproj)
	dotnet build 2-runtime/threading/tests/apps/SchedBench -c $(CONFIG) --nologo -v q

$(RUNTIMEBENCH_DLL): $(wildcard 2-runtime/common/tests/apps/RuntimeBench/*.cs 2-runtime/common/tests/apps/RuntimeBench/*.csproj)
	dotnet build 2-runtime/common/tests/apps/RuntimeBench -c $(CONFIG) --nologo -v q

$(LEAKY_DLL): $(wildcard 2-runtime/contexts/tests/apps/Leaky/*.cs 2-runtime/contexts/tests/apps/Leaky/*.csproj)
	dotnet build 2-runtime/contexts/tests/apps/Leaky -c $(CONFIG) --nologo -v q

$(CHURN_DLL): $(wildcard 2-runtime/contexts/tests/apps/Churn/*.cs 2-runtime/contexts/tests/apps/Churn/*.csproj)
	dotnet build 2-runtime/contexts/tests/apps/Churn -c $(CONFIG) --nologo -v q

$(JSON_DLL): $(wildcard 2-runtime/contexts/tests/apps/Json/*.cs 2-runtime/contexts/tests/apps/Json/*.csproj)
	dotnet build 2-runtime/contexts/tests/apps/Json -c $(CONFIG) --nologo -v q

$(DERIVED_DLL): $(wildcard 2-runtime/code/tests/apps/Derived/*.cs 2-runtime/code/tests/apps/Derived/*.csproj) $(OBJECTS_DLL)
	dotnet build 2-runtime/code/tests/apps/Derived -c $(CONFIG) --nologo -v q

$(OSNET_STACKTRACE_DLL): $(wildcard 2-runtime/common/System.Private.StackTraceMetadata/*.cs 2-runtime/common/System.Private.StackTraceMetadata/*.csproj)
	dotnet build 2-runtime/common/System.Private.StackTraceMetadata -c $(CONFIG) --nologo -v q

# Sources generated from the pinned dotnet/runtime: rerun after OsNetRuntimeVersion moves (Directory.Build.props) and
# commit what changed. The JIT-EE callback table (its slot order is the JIT wrapper's ABI) and the type system's file list.
regen: $(RUNTIME_SRC)/.complete
	python3 -I 2-runtime/code/jit/gen-jit-callbacks.py $(RUNTIME_SRC)
	python3 -I 2-runtime/types/tools/gen-typesystem-sources/gen-typesystem-sources.py $(RUNTIME_SRC)

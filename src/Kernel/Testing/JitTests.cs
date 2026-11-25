using OsNet.Kernel.Runtime.Jit;

namespace OsNet.Kernel.Testing
{
    /// <summary>RyuJIT compiling IL inside the kernel (spike S1): primitive methods given as raw IL.</summary>
    internal static unsafe class JitTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("jit.add", &CompilesAndRunsAdd);
            run.Run("jit.loop_with_locals", &CompilesLoopWithLocals);
            run.Run("jit.branches_and_long_math", &CompilesBranchesAndLongArithmetic);
        }

        private static void* Compile(byte* il, uint ilSize, uint maxStack, CorInfoType returnType,
            CorInfoType* parameters, ushort parameterCount, CorInfoType* locals, ushort localCount)
        {
            JitInterface.StaticMethod method = default;
            method.IL = il;
            method.ILSize = ilSize;
            method.MaxStack = maxStack;
            method.ReturnType = returnType;
            method.ParameterTypes = parameters;
            method.ParameterCount = parameterCount;
            method.LocalTypes = locals;
            method.LocalCount = localCount;
            return JitInterface.CompileStatic(&method, out _);
        }

        private static void CompilesAndRunsAdd()
        {
            byte* il = stackalloc byte[] { 0x02, 0x03, 0x58, 0x2A };                  // ldarg.0 ldarg.1 add ret
            CorInfoType* parameters = stackalloc CorInfoType[] { CorInfoType.Int, CorInfoType.Int };
            void* code = Compile(il, 4, 2, CorInfoType.Int, parameters, 2, null, 0);
            Assert.True(code != null, "compiled");
            if (code != null)
                Assert.Equal(42, (ulong)((delegate*<int, int, int>)code)(40, 2), "Add(40, 2)");
        }

        private static void CompilesLoopWithLocals()
        {
            // int Sum(int n) { int total = 0; for (int i = 1; i <= n; i++) total += i; return total; }
            byte* il = stackalloc byte[]
            {
                0x16, 0x0A,             // ldc.i4.0; stloc.0
                0x17, 0x0B,             // ldc.i4.1; stloc.1
                0x2B, 0x08,             // br.s COND
                0x06, 0x07, 0x58, 0x0A, // LOOP: ldloc.0 ldloc.1 add stloc.0
                0x07, 0x17, 0x58, 0x0B, //       ldloc.1 ldc.i4.1 add stloc.1
                0x07, 0x02, 0x31, 0xF4, // COND: ldloc.1 ldarg.0 ble.s LOOP
                0x06, 0x2A,             // ldloc.0 ret
            };
            CorInfoType* parameters = stackalloc CorInfoType[] { CorInfoType.Int };
            CorInfoType* locals = stackalloc CorInfoType[] { CorInfoType.Int, CorInfoType.Int };
            void* code = Compile(il, 20, 2, CorInfoType.Int, parameters, 1, locals, 2);
            Assert.True(code != null, "compiled");
            if (code == null)
                return;
            var sum = (delegate*<int, int>)code;
            Assert.Equal(5050, (ulong)sum(100), "Sum(100)");
            Assert.Equal(0, (ulong)sum(0), "Sum(0)");
        }

        private static void CompilesBranchesAndLongArithmetic()
        {
            // long Clamp(long x, long low, long high) => x < low ? low : (x > high ? high : x) * 3;
            byte* il = stackalloc byte[]
            {
                0x02, 0x03, 0x2F, 0x02, // ldarg.0 ldarg.1 bge.s +2
                0x03, 0x2A,             // ldarg.1 ret
                0x02, 0x04, 0x31, 0x02, // ldarg.0 ldarg.2 ble.s +2
                0x04, 0x2A,             // ldarg.2 ret
                0x02, 0x19, 0x6A, 0x5A, // ldarg.0 ldc.i4.3 conv.i8 mul
                0x2A,                   // ret
            };
            CorInfoType* parameters = stackalloc CorInfoType[] { CorInfoType.Long, CorInfoType.Long, CorInfoType.Long };
            void* code = Compile(il, 17, 2, CorInfoType.Long, parameters, 3, null, 0);
            Assert.True(code != null, "compiled");
            if (code == null)
                return;
            var clamp = (delegate*<long, long, long, long>)code;
            Assert.Equal(10, (ulong)clamp(-5, 10, 1_000_000_000_000), "below the range");
            Assert.Equal(1_000_000_000_000, (ulong)clamp(5_000_000_000_000, 10, 1_000_000_000_000), "above the range");
            Assert.Equal(3_000_000_000, (ulong)clamp(1_000_000_000, 10, 1_000_000_000_000), "inside the range, times 3 in 64 bits");
        }
    }
}

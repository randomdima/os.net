using System;
using System.Runtime.CompilerServices;

namespace OsNet.Kernel.Testing
{
    /// <summary>Managed exception dispatch: two-pass search and unwind through the kernel's stack-frame iterator.</summary>
    internal static unsafe class ExceptionTests
    {
        public static void Register(ref TestRun run)
        {
            run.Run("exceptions.catch_from_nested_call", &CatchesExceptionFromNestedCall);
            run.Run("exceptions.catch_selects_type", &CatchSelectsMatchingType);
            run.Run("exceptions.finally_on_exception", &FinallyRunsWhenUnwinding);
            run.Run("exceptions.finally_on_normal_exit", &FinallyRunsOnNormalExit);
            run.Run("exceptions.filter", &FilterSelectsHandler);
            run.Run("exceptions.rethrow", &RethrowReachesOuterHandler);
            run.Run("exceptions.runtime_checks", &RuntimeChecksThrowCatchableExceptions);
            run.Run("exceptions.many_throws", &ManyThrowsKeepStackBalanced);
            run.Run("exceptions.throw_in_catch", &NewExceptionFromCatchReachesOuterHandler);
            run.Run("exceptions.throw_in_finally", &ExceptionFromFinallyReplacesOriginal);
            run.Run("exceptions.throw_in_filter", &ExceptionInFilterMeansNoMatch);
            run.Run("exceptions.null_dereference", &NullDereferenceThrowsNullReferenceException);
            run.Run("exceptions.divide_by_zero", &DivideByZeroThrows);
        }

        private sealed class KernelTestException : Exception
        {
            public readonly int Code;
            public KernelTestException(int code) { Code = code; }
        }

        private static int s_finallyCount;
        private static int s_depthReached;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Throw(int code) => throw new KernelTestException(code);

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowFromDepth(int depth, int code)
        {
            s_depthReached = depth;
            if (depth == 0)
                Throw(code);
            else
                ThrowFromDepth(depth - 1, code);
            s_depthReached = -1;   // unreachable; keeps the recursion from becoming a tail call
        }

        private static void CatchesExceptionFromNestedCall()
        {
            int caught = 0;
            try
            {
                ThrowFromDepth(5, 42);
            }
            catch (KernelTestException e)
            {
                caught = e.Code;
            }
            Assert.Equal(42, (ulong)caught, "caught exception carries its payload");
            Assert.Equal(0, (ulong)s_depthReached, "exception came from the innermost frame");
        }

        private static void CatchSelectsMatchingType()
        {
            int handler = 0;
            try
            {
                Throw(1);
            }
            catch (InvalidOperationException)
            {
                handler = 1;
            }
            catch (KernelTestException)
            {
                handler = 2;
            }
            catch (Exception)
            {
                handler = 3;
            }
            Assert.Equal(2, (ulong)handler, "first matching catch clause runs");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowThroughFinally(int code)
        {
            try
            {
                Throw(code);
            }
            finally
            {
                s_finallyCount++;
            }
        }

        private static void FinallyRunsWhenUnwinding()
        {
            s_finallyCount = 0;
            bool caught = false;
            try
            {
                ThrowThroughFinally(7);
            }
            catch (KernelTestException)
            {
                caught = true;
            }
            Assert.True(caught, "exception propagated past the finally");
            Assert.Equal(1, (ulong)s_finallyCount, "finally ran once during unwind");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int ReturnThroughFinally()
        {
            try
            {
                return 5;
            }
            finally
            {
                s_finallyCount++;
            }
        }

        private static void FinallyRunsOnNormalExit()
        {
            s_finallyCount = 0;
            Assert.Equal(5, (ulong)ReturnThroughFinally(), "return value");
            Assert.Equal(1, (ulong)s_finallyCount, "finally ran on return");
        }

        private static void FilterSelectsHandler()
        {
            int handler = 0;
            try
            {
                Throw(2);
            }
            catch (KernelTestException e) when (e.Code == 1)
            {
                handler = 1;
            }
            catch (KernelTestException e) when (e.Code == 2)
            {
                handler = 2;
            }
            Assert.Equal(2, (ulong)handler, "filter chose the second handler");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CatchAndRethrow()
        {
            try
            {
                Throw(9);
            }
            catch (KernelTestException)
            {
                s_finallyCount++;
                throw;
            }
        }

        private static void RethrowReachesOuterHandler()
        {
            s_finallyCount = 0;
            int code = 0;
            try
            {
                CatchAndRethrow();
            }
            catch (KernelTestException e)
            {
                code = e.Code;
            }
            Assert.Equal(1, (ulong)s_finallyCount, "inner handler ran");
            Assert.Equal(9, (ulong)code, "outer handler got the same exception");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Index(int[] array, int i) => array[i];

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static object Opaque(object o) => o;

        private static void RuntimeChecksThrowCatchableExceptions()
        {
            bool indexCaught = false;
            try
            {
                Index(new int[2], 5);
            }
            catch (IndexOutOfRangeException)
            {
                indexCaught = true;
            }
            Assert.True(indexCaught, "bounds check throws IndexOutOfRangeException");

            bool castCaught = false;
            try
            {
                var e = (KernelTestException)Opaque(new object());
                Assert.True(e == null, "unreachable");
            }
            catch (InvalidCastException)
            {
                castCaught = true;
            }
            Assert.True(castCaught, "failed cast throws InvalidCastException");
        }

        private static void ManyThrowsKeepStackBalanced()
        {
            int caught = 0;
            for (int i = 0; i < 500; i++)
            {
                try
                {
                    ThrowFromDepth(i % 8, i);
                }
                catch (KernelTestException e)
                {
                    if (e.Code == i)
                        caught++;
                }
            }
            Assert.Equal(500, (ulong)caught, "every throw caught by its own handler");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void CatchAndThrowNew()
        {
            try
            {
                Throw(1);
            }
            catch (KernelTestException)
            {
                Throw(2);
            }
        }

        private static void NewExceptionFromCatchReachesOuterHandler()
        {
            int code = 0;
            try
            {
                CatchAndThrowNew();
            }
            catch (KernelTestException e)
            {
                code = e.Code;
            }
            Assert.Equal(2, (ulong)code, "outer handler sees the exception thrown by the catch block");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void ThrowFromFinallyWhileUnwinding()
        {
            try
            {
                Throw(3);
            }
            finally
            {
                Throw(4);
            }
        }

        private static void ExceptionFromFinallyReplacesOriginal()
        {
            int code = 0;
            try
            {
                ThrowFromFinallyWhileUnwinding();
            }
            catch (KernelTestException e)
            {
                code = e.Code;
            }
            Assert.Equal(4, (ulong)code, "exception escaping a finally replaces the one being unwound");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static bool ThrowingFilter(KernelTestException e)
        {
            Throw(99);
            return true;
        }

        private static void ExceptionInFilterMeansNoMatch()
        {
            int handler = 0;
            try
            {
                Throw(5);
            }
            catch (KernelTestException e) when (ThrowingFilter(e))
            {
                handler = 1;
            }
            catch (KernelTestException e)
            {
                handler = e.Code;
            }
            Assert.Equal(5, (ulong)handler, "a filter that throws counts as false; the next clause catches");
        }

        private sealed class Holder
        {
            public long Field;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static Holder NoHolder() => null;

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static long ReadField(Holder holder) => holder.Field++;

        private static void NullDereferenceThrowsNullReferenceException()
        {
            int caught = 0;
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    ReadField(NoHolder());
                }
                catch (NullReferenceException)
                {
                    caught++;
                }
            }
            Assert.Equal(3, (ulong)caught, "field access through null raised NullReferenceException each time");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int Divide(int a, int b) => a / b;

        private static void DivideByZeroThrows()
        {
            bool caught = false;
            try
            {
                Divide(10, 0);
            }
            catch (DivideByZeroException)
            {
                caught = true;
            }
            Assert.True(caught, "integer division by zero raised DivideByZeroException");
        }
    }
}

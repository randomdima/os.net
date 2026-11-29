using System;
using Internal.TypeSystem;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// A method could not be compiled: its IL refers to something that does not load (a missing assembly, type or
    /// member), is invalid, or the JIT gave up. Reaches the app as the matching app-world exception
    /// (<see cref="AppExceptionNamespace"/>, <see cref="AppExceptionName"/>).
    /// </summary>
    internal sealed class JitFailure : Exception
    {
        public JitFailure(MethodDesc method, Exception cause)
            : base(Describe(method, cause), cause)
        {
            (AppExceptionNamespace, AppExceptionName) = cause switch
            {
                TypeSystemException.FileNotFoundException => ("System.IO", "FileNotFoundException"),
                TypeSystemException.MissingMethodException => ("System", "MissingMethodException"),
                TypeSystemException.MissingFieldException => ("System", "MissingFieldException"),
                TypeSystemException.TypeLoadException => ("System", "TypeLoadException"),
                TypeSystemException.BadImageFormatException => ("System", "BadImageFormatException"),
                _ => ("System", "InvalidProgramException"),
            };
        }

        public string AppExceptionNamespace { get; }
        public string AppExceptionName { get; }

        private static string Describe(MethodDesc method, Exception cause)
        {
            string reason = cause == null ? "the JIT reported failure" : cause.GetType().Name + ": " + cause.Message;
            if (cause is TypeSystemException typeSystem && typeSystem.Arguments.Count != 0)
                reason += " (" + string.Join(", ", typeSystem.Arguments) + ")";
            return "cannot compile " + method.ToString() + ": " + reason;
        }
    }
}

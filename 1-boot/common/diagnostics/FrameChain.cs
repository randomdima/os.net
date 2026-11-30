namespace OsNet.Kernel.Diagnostics
{
    /// <summary>
    /// The frame-pointer chain the diagnostics walk (ILC and RyuJIT lay frames out as <c>[rbp]</c> = the caller's rbp,
    /// <c>[rbp + 8]</c> = the return address), and the hook that names JIT-compiled code in it.
    /// </summary>
    /// <remarks>
    /// Tail calls leave no frame and a frameless leaf is not in the chain, so callers can be missing. Allocation-free, for
    /// interrupt handlers and panics.
    /// </remarks>
    internal static unsafe class FrameChain
    {
        /// <summary>Names code the kernel image's symbols do not cover (JIT-compiled methods); set by the execution engine.</summary>
        public static delegate*<ulong, string> DescribeCode;

        /// <summary>
        /// The return addresses up the chain from <paramref name="rbp"/>, while frames lie in [<paramref name="stackBottom"/>,
        /// <paramref name="stackTop"/>) and grow upward; returns how many were written.
        /// </summary>
        public static int Walk(ulong rbp, ulong stackBottom, ulong stackTop, ulong* returnAddresses, int capacity)
        {
            int count = 0;
            while (count < capacity && rbp >= stackBottom && rbp + 16 <= stackTop && (rbp & 7) == 0)
            {
                ulong returnAddress = ((ulong*)rbp)[1];
                if (returnAddress == 0)
                    break;
                returnAddresses[count++] = returnAddress;
                ulong next = *(ulong*)rbp;
                if (next <= rbp)
                    break;
                rbp = next;
            }
            return count;
        }
    }
}

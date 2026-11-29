using System.Runtime;

namespace OsNet.Kernel.Platform
{
    /// <summary>
    /// <c>PosixSignalRegistration</c>'s exports (pal_signal.c), so the Generic Host's console lifetime can register for
    /// SIGINT, SIGQUIT and SIGTERM. Registrations are accepted and recorded; os.net raises no signals yet.
    /// </summary>
    internal static unsafe class SystemNativeSignals
    {
        // Linux numbers, as pal_signal.c returns them on Linux.
        private const int SIGHUP = 1, SIGINT = 2, SIGQUIT = 3, SIGKILL = 9, SIGTERM = 15, SIGCHLD = 17, SIGCONT = 18, SIGSTOP = 19,
            SIGTSTP = 20, SIGTTIN = 21, SIGTTOU = 22, SIGWINCH = 28;
        private const int SignalMax = 64;

        private static ulong s_enabled;

        /// <summary>A PosixSignal value (negative for the named ones) to the platform's signal number; 0 if invalid.</summary>
        [RuntimeExport("SystemNative_GetPlatformSignalNumber")]
        private static int GetPlatformSignalNumber(int signal) => signal switch
        {
            -1 => SIGHUP,
            -2 => SIGINT,
            -3 => SIGQUIT,
            -4 => SIGTERM,
            -5 => SIGCHLD,
            -6 => SIGCONT,
            -7 => SIGWINCH,
            -8 => SIGTTIN,
            -9 => SIGTTOU,
            -10 => SIGTSTP,
            -11 => SIGKILL,
            > 0 and <= SignalMax => signal,
            _ => 0,
        };

        [RuntimeExport("SystemNative_GetPlatformSIGSTOP")]
        private static int GetPlatformSIGSTOP() => SIGSTOP;

        /// <summary>The app CoreLib's dispatcher, (signal number, PosixSignal) → handled; not kept while nothing raises signals.</summary>
        [RuntimeExport("SystemNative_SetPosixSignalHandler")]
        private static void SetPosixSignalHandler(delegate* unmanaged<int, int, int> handler) { }

        /// <returns>1: the handler is installed.</returns>
        [RuntimeExport("SystemNative_EnablePosixSignalHandling")]
        private static int EnablePosixSignalHandling(int signalCode)
        {
            if (signalCode is <= 0 or > SignalMax)
                return 0;
            System.Threading.Interlocked.Or(ref s_enabled, 1UL << (signalCode - 1));
            return 1;
        }

        [RuntimeExport("SystemNative_DisablePosixSignalHandling")]
        private static void DisablePosixSignalHandling(int signalCode)
        {
            if (signalCode is > 0 and <= SignalMax)
                System.Threading.Interlocked.And(ref s_enabled, ~(1UL << (signalCode - 1)));
        }

        /// <summary>The default action of a signal no registration cancelled: none, as no signal is ever raised.</summary>
        [RuntimeExport("SystemNative_HandleNonCanceledPosixSignal")]
        private static void HandleNonCanceledPosixSignal(int signalCode) { }
    }
}

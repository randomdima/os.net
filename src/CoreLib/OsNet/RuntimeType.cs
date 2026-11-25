namespace System
{
    /// <summary>
    /// Class handle RyuJIT requests (CLASSID_RUNTIME_TYPE) while optimising type checks. Test.CoreLib's
    /// <see cref="Type"/> is sealed by a private constructor, so this does not derive from it; no instances exist.
    /// </summary>
    internal sealed class RuntimeType
    {
    }
}

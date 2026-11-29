namespace Internal.TypeSystem
{
    /// <summary>Replaces upstream's <c>TypeSystemException.Resources.cs</c>: the kernel carries no resources.</summary>
    public partial class TypeSystemException
    {
        public static string GetFormatString(ExceptionStringID id) => id.ToString() + " {0}";
    }
}

using Internal.Text;
using Internal.TypeSystem;

namespace ILCompiler
{
    /// <summary>
    /// The members of upstream's Common/Compiler/MethodExtensions.cs that the IL provider uses, copied from the
    /// pinned version: that file as a whole depends on ILC's dependency graph (NodeFactory).
    /// </summary>
    public static class MethodExtensions
    {
        public static bool ReturnsTaskOrValueTask(this MethodSignature method)
        {
            TypeDesc ret = method.ReturnType;
            if (ret is MetadataType md
                && md.Module == method.Context.SystemModule
                && md.Namespace == "System.Threading.Tasks"u8)
            {
                Utf8Span name = md.Name;
                if (name == "Task"u8 || name == "Task`1"u8 || name == "ValueTask"u8 || name == "ValueTask`1"u8)
                    return true;
            }
            return false;
        }

        public static bool IsAsyncCall(this MethodDesc method)
            => method.IsAsyncVariant() || method.IsReturnDroppingAsyncThunk()
                || (method.IsAsync && !method.GetTypicalMethodDefinition().Signature.ReturnsTaskOrValueTask());

        public static bool SupportsAsyncVersionCodegen(this MethodDesc method)
            => method.IsAsyncVariant() && method.IsAsyncThunk() && !method.IsReturnDroppingAsyncThunk();
    }
}

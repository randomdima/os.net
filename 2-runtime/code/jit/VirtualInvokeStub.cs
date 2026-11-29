using Internal.IL;
using Internal.IL.Stubs;
using Internal.Text;
using Internal.TypeSystem;

namespace OsNet.Kernel.Execution
{
    /// <summary>
    /// What reflection invokes for a virtual method: a static method taking <c>this</c> as its first parameter that
    /// calls the method virtually, so <c>MethodInfo.Invoke</c> reaches the receiver's override (an abstract method's
    /// implementation included). Its register use matches the instance method's, so the dynamic-invoke thunk for the
    /// instance signature calls it unchanged.
    /// </summary>
    /// <remarks>ILC instead lists virtual methods with HasVirtualInvoke and resolves the slot at invoke time.</remarks>
    internal sealed partial class VirtualInvokeStub : ILStubMethod
    {
        private readonly TypeDesc _owningType;
        private readonly MethodDesc _target;
        private MethodSignature _signature;

        public VirtualInvokeStub(TypeDesc owningType, MethodDesc target)
        {
            _owningType = owningType;
            _target = target;
        }

        public override TypeSystemContext Context => _target.Context;

        public override TypeDesc OwningType => _owningType;

        public override MethodSignature Signature
        {
            get
            {
                if (_signature == null)
                {
                    MethodSignature target = _target.Signature;
                    var parameters = new TypeDesc[target.Length + 1];
                    parameters[0] = _target.OwningType;
                    for (int i = 0; i < target.Length; i++)
                        parameters[i + 1] = target[i];
                    _signature = new MethodSignature(MethodSignatureFlags.Static, 0, target.ReturnType, parameters);
                }
                return _signature;
            }
        }

        public override Utf8Span Name => "VirtualInvoke"u8;

        public override string DiagnosticName => "VirtualInvoke " + _target.ToString();

        public override MethodIL EmitIL()
        {
            var emitter = new ILEmitter();
            ILCodeStream code = emitter.NewCodeStream();
            for (int i = 0; i < Signature.Length; i++)
                code.EmitLdArg(i);
            code.Emit(ILOpcode.callvirt, emitter.NewToken(_target));
            code.Emit(ILOpcode.ret);
            return emitter.Link(this);
        }

        protected internal override int ClassCode => 0x05_17_1E_00;

        protected internal override int CompareToImpl(MethodDesc other, TypeSystemComparer comparer)
            => comparer.Compare(_target, ((VirtualInvokeStub)other)._target);
    }
}

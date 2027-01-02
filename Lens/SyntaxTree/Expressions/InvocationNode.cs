using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Lens.Compiler;
using Lens.Compiler.Entities;
using Lens.Resolver;
using Lens.SyntaxTree.Declarations.Functions;
using Lens.SyntaxTree.Expressions.GetSet;
using Lens.SyntaxTree.Literals;
using Lens.Translations;
using Lens.Utils;

namespace Lens.SyntaxTree.Expressions
{
    /// <summary>
    /// A node representing a method being invoked.
    /// </summary>
    internal class InvocationNode : InvocationNodeBase
    {
        #region Binding

        /// <summary>
        /// What binding learned about this invocation.
        /// </summary>
        private class Binding : InvocationBinding
        {
            /// <summary>
            /// The method the invocation resolved to.
            /// </summary>
            public MethodWrapper Method;

            /// <summary>
            /// The expression to invoke the method on. Null for functions and static methods.
            /// </summary>
            public NodeBase InvocationSource;

            /// <summary>
            /// The resolved type hints of a generic method or delegate, if any were given.
            /// </summary>
            public TypeEntry[] TypeHints;

            /// <summary>
            /// The call on a member that this call stands for, when the name being called belongs
            /// to an enclosing 'with' block.
            /// </summary>
            public InvocationNode WithCall;
        }

        protected override InvocationBinding GetBinding(Context ctx)
        {
            return ctx.BindingOf<Binding>(this);
        }

        protected override CallableWrapperBase GetWrapper(Context ctx)
        {
            return ctx.BindingOf<Binding>(this).Method;
        }

        /// <summary>
        /// The expression the call is made on, or null for a static method, a function and an
        /// extension method - the latter has its receiver among the arguments instead.
        /// </summary>
        internal NodeBase BoundInvocationSource(Context ctx)
        {
            return ctx.BindingOf<Binding>(this).InvocationSource;
        }

        #endregion

        #region Fields

        /// <summary>
        /// Entire invokable expression, like:
        /// myFunc
        /// type::myMethod
        /// obj.myMethod
        /// </summary>
        public NodeBase Expression { get; set; }

        #endregion

        #region Resolve

        protected override TypeEntry ResolveInternal(Context ctx, bool mustReturn)
        {
            var binding = ctx.BindingOf<Binding>(this);

            // a name an enclosing 'with' block claims is a member of what the block was opened on,
            // and the call is bound as the member call it stands for
            binding.WithCall = CreateWithCall(ctx);
            if (binding.WithCall != null)
                return binding.WithCall.Resolve(ctx, mustReturn);

            // resolve the argument types
            base.ResolveInternal(ctx, mustReturn);

            if (Expression is GetMemberNode)
                ResolveGetMember(ctx, binding, Expression as GetMemberNode);
            else if (Expression is GetIdentifierNode)
                ResolveGetIdentifier(ctx, binding, Expression as GetIdentifierNode);
            else
                ResolveExpression(ctx, binding, Expression);

            ApplyLambdaArgTypes(ctx);

            CheckArgumentRefness(ctx);

            CheckMemberInSafeMode(ctx, binding.Method);

            ctx.CheckObsolete(this, binding.Method);

            CheckGenericArgumentsRefness(binding.Method);

            CheckReceiverRefness(ctx, binding);

            // a member that returns 'T&' hands back a location rather than a value, and the call
            // is an expression of type T: the pointer is dereferenced right after the call, below
            return ResolvePartial(binding.Method, binding.Method.ReturnType.Dereferenced(), binding.ArgTypes);
        }

        /// <summary>
        /// Rewrites a call of a bare name into a call on the member of that name, if the name
        /// belongs to an enclosing 'with' block. Returns null when it does not.
        /// </summary>
        private InvocationNode CreateWithCall(Context ctx)
        {
            if (!(Expression is GetIdentifierNode identifier) || identifier.Local != null)
                return null;

            var frame = ctx.FindWithFrame(identifier.Identifier);
            if (frame == null)
                return null;

            ctx.RecordWithReference(identifier, frame, identifier.Identifier);

            var result = new InvocationNode
            {
                Expression = frame.CreateGetter(identifier, identifier.Identifier, identifier.TypeHints),
                Arguments = Arguments
            };

            result.StartLocation = StartLocation;
            result.EndLocation = EndLocation;

            return result;
        }

        /// <summary>
        /// Reports a ref struct that has been inferred as, or given as, a type argument of the
        /// call.
        ///
        /// The CLI forbids one absent an 'allows ref struct' anti-constraint, which the compiler
        /// does not model, and a call site that instantiates a generic over one produces IL that
        /// fails verification when it is first executed. Every route to a generic method - a
        /// declared function, an imported one, one reached through an instantiation - ends up with
        /// the arguments recorded on the wrapper, so they are checked here rather than at each.
        /// </summary>
        private void CheckGenericArgumentsRefness(MethodWrapper method)
        {
            var arguments = method.GenericArguments;
            if (arguments == null)
                return;

            foreach (var curr in arguments)
                if (!ReferenceEquals(curr, null) && curr.IsByRefLike)
                    Error(CompilerMessages.RefStructGenericArgument, curr, method.Name);
        }

        /// <summary>
        /// Reports a call on a ref struct receiver that reaches a member the ref struct does not
        /// declare itself.
        ///
        /// Everything object and ValueType declare is reached by boxing the receiver, so calling
        /// one on a ref struct that does not override it - ToString on a ref struct that has none
        /// of its own - has no valid encoding at all. Nothing rejects the IL when it is written,
        /// and the runtime aborts the process rather than throwing when the method first runs.
        /// </summary>
        private void CheckReceiverRefness(Context ctx, Binding binding)
        {
            var source = binding.InvocationSource;
            if (source == null || binding.Method.IsStatic)
                return;

            var receiverType = source.Resolve(ctx);
            if (!receiverType.IsByRefLike)
                return;

            // the wrapper's own DeclaringType is the type the lookup started from, not the type
            // that declares the member, and only the latter says whether the receiver has to be
            // boxed. Reading it off the MethodInfo is safe here and nowhere else: a ref struct is
            // always a host type, so its members have one whether or not anything was emitted.
            var declaringType = binding.Method.MethodInfo?.DeclaringType;
            if (declaringType != null && !declaringType.IsValueType)
                Error(CompilerMessages.RefStructBoxed, receiverType, TypeEntryCache.Of(declaringType));
        }

        /// <summary>
        /// Resolves the method if the expression was a member getter (obj.field or type::field).
        /// </summary>
        private void ResolveGetMember(Context ctx, Binding binding, GetMemberNode node)
        {
            binding.InvocationSource = node.Expression;

            // a static access names its type either as a signature the script wrote or as a type
            // the compiler already has in hand, and a lowering that calls a known method of a known
            // type does the latter
            var type = binding.InvocationSource != null
                ? binding.InvocationSource.Resolve(ctx)
                : (node.StaticTypeInfo ?? ctx.ResolveType(node.StaticType));

            CheckTypeInSafeMode(ctx, type);

            if (node.TypeHints != null && node.TypeHints.Count > 0)
                binding.TypeHints = node.TypeHints.Select(x => ctx.ResolveType(x, true)).ToArray();

            try
            {
                // resolve a normal method
                try
                {
                    binding.Method = ctx.ResolveMethod(
                        type,
                        node.MemberName,
                        binding.ArgTypes,
                        binding.TypeHints,
                        (idx, types) => ctx.ResolveLambda(binding.Arguments[idx] as LambdaNode, TypeEntryCache.Of(types)).Materialize(),
                        // the entry-side resolver is the one a receiver made of declarations needs:
                        // List<SomeRecord> has no CLR type to infer through until it is emitted
                        (idx, types) => ctx.ResolveLambda(binding.Arguments[idx] as LambdaNode, types)
                    );

                    if (binding.Method.IsStatic)
                        binding.InvocationSource = null;

                    return;
                }
                catch (KeyNotFoundException)
                {
                    // a static call has a field and a property left to try - either may hold a
                    // delegate - but not the extension method paths further down, which pass the
                    // receiver as argument zero and a static call has no receiver to pass
                }

                // resolve a callable field
                try
                {
                    ctx.ResolveField(type, node.MemberName);
                    ResolveExpression(ctx, binding, node);
                    return;
                }
                catch (KeyNotFoundException)
                {
                }

                // resolve a callable property
                try
                {
                    ctx.ResolveProperty(type, node.MemberName);
                    ResolveExpression(ctx, binding, node);
                    return;
                }
                catch (KeyNotFoundException)
                {
                }

                // a static call is out of options here: what is left is the extension method
                // search, and that needs a receiver to hand over as argument zero
                if (binding.InvocationSource == null)
                    ErrorMethodNotFound(ctx, type, node, binding.ArgTypes, CompilerMessages.TypeStaticMethodNotFound);

                // the call is an extension method call after all: the receiver becomes argument
                // zero, which is a binding result and does not touch the node's own argument list
                binding.Arguments = (binding.Arguments[0] is UnitNode)
                    ? new List<NodeBase> {binding.InvocationSource}
                    : new[] {binding.InvocationSource}.Union(binding.Arguments).ToList();

                var oldArgTypes = binding.ArgTypes;
                binding.ArgTypes = binding.Arguments.Select(a => a.Resolve(ctx)).ToArray();
                binding.InvocationSource = null;

                try
                {
                    // resolve a local function that is implicitly used as an extension method
                    binding.Method = ctx.ResolveMethod(
                        ctx.MainType.TypeInfo,
                        node.MemberName,
                        binding.ArgTypes,
                        resolver: (idx, types) => ctx.ResolveLambda(binding.Arguments[idx] as LambdaNode, TypeEntryCache.Of(types)).Materialize()
                    );

                    return;
                }
                catch (KeyNotFoundException)
                {
                }

                // resolve a declared extension method
                // most time-consuming operation, therefore is last checked
                try
                {
                    if (!ctx.Options.AllowExtensionMethods)
                        throw new KeyNotFoundException();

                    binding.Method = ctx.ResolveExtensionMethod(
                        type,
                        node.MemberName,
                        oldArgTypes,
                        binding.TypeHints,
                        (idx, types) => ctx.ResolveLambda(binding.Arguments[idx] as LambdaNode, TypeEntryCache.Of(types)).Materialize(),
                        // the receiver has become argument zero above, so both resolvers index the
                        // same list; the entry-side one is what a receiver made of declarations needs
                        (idx, types) => ctx.ResolveLambda(binding.Arguments[idx] as LambdaNode, types)
                    );
                }
                catch (KeyNotFoundException)
                {
                    var msg = node.StaticType != null || node.StaticTypeInfo != null
                        ? CompilerMessages.TypeStaticMethodNotFound
                        : CompilerMessages.TypeMethodNotFound;

                    // the argument types the call was written with, rather than the ones the
                    // extension method search rewrote them into
                    ErrorMethodNotFound(ctx, type, node, oldArgTypes, msg);
                }
            }
            catch (AmbiguousMatchException)
            {
                Error(CompilerMessages.TypeMethodInvocationAmbiguous, type, node.MemberName);
            }
        }

        /// <summary>
        /// Reports a call that bound to nothing, saying which of the two things went wrong: the
        /// type has no member of that name at all, or it has, and none of its overloads accepts
        /// what the call passes. The second is by far the more common mistake, and being told the
        /// name does not exist sends the reader looking for the wrong thing.
        /// </summary>
        [ContractAnnotation("=> halt")]
        private void ErrorMethodNotFound(Context ctx, TypeEntry type, GetMemberNode node, TypeEntry[] argTypes, string notFoundMessage)
        {
            if (ctx.HasMethodNamed(type, node.MemberName))
                Error(CompilerMessages.TypeMethodArgumentsMismatch, type, node.MemberName, FormatArgumentTypes(argTypes));

            Error(notFoundMessage, type, node.MemberName);
        }

        /// <summary>
        /// Renders the argument types of a call the way a signature spells them.
        /// </summary>
        private static string FormatArgumentTypes(TypeEntry[] argTypes)
        {
            return argTypes == null || argTypes.Length == 0
                ? "()"
                : "(" + string.Join(", ", argTypes.Select(x => ReferenceEquals(x, null) ? "?" : x.ToString())) + ")";
        }

        /// <summary>
        /// Resolves the method as a global function, imported property or a local variable with a delegate.
        /// </summary>
        private void ResolveGetIdentifier(Context ctx, Binding binding, GetIdentifierNode node)
        {
            // local
            var nameInfo = ctx.Scope.FindLocal(node.Identifier);
            if (nameInfo != null)
            {
                ResolveExpression(ctx, binding, node);
                return;
            }

            if (node.TypeHints != null && node.TypeHints.Count > 0)
                binding.TypeHints = node.TypeHints.Select(x => ctx.ResolveType(x, true)).ToArray();

            // function
            try
            {
                binding.Method = ctx.ResolveMethod(
                    ctx.MainType.TypeInfo,
                    node.Identifier,
                    binding.ArgTypes,
                    binding.TypeHints,
                    (idx, types) => ctx.ResolveLambda(binding.Arguments[idx] as LambdaNode, TypeEntryCache.Of(types)).Materialize()
                );

                if (binding.Method == null)
                    throw new KeyNotFoundException();

                if (binding.ArgTypes.Length == 0 && node.Identifier.IsAnyOf(EntityNames.RunMethodName, EntityNames.RunAsyncMethodName, EntityNames.EntryPointMethodName))
                    Error(CompilerMessages.ReservedFunctionInvocation, node.Identifier);

                return;
            }
            catch (AmbiguousMatchException)
            {
                Error(CompilerMessages.FunctionInvocationAmbiguous, node.Identifier);
            }
            catch (TypeMatchException ex)
            {
                Error(ex.Message, node);
            }
            catch (KeyNotFoundException)
            {
            }

            // global property with a delegate
            try
            {
                ctx.ResolveGlobalProperty(node.Identifier);
                ResolveExpression(ctx, binding, node);
            }
            catch (KeyNotFoundException)
            {
                Error(CompilerMessages.FunctionNotFound, node.Identifier);
            }
        }

        /// <summary>
        /// Resolves a method from the expression, considering it an instance of a delegate type.
        /// </summary>
        private void ResolveExpression(Context ctx, Binding binding, NodeBase node)
        {
            // nothing here names a delegate for a lambda literal to become - it is being called,
            // not passed - so the literal settles into the delegate its own signature describes
            var exprType = ctx.SettleLambda(node);
            if (!exprType.IsCallableType())
                Error(CompilerMessages.TypeNotCallable, exprType);

            try
            {
                // argtypes are required for partial application
                binding.Method = ctx.ResolveMethod(exprType, "Invoke", binding.ArgTypes);
            }
            catch (KeyNotFoundException)
            {
                // delegate argument types are mismatched:
                // infer whatever method there is and detect actual error
                binding.Method = ctx.ResolveMethod(exprType, "Invoke");

                var argTypes = binding.Method.ArgumentTypes;
                if (argTypes.Length != binding.ArgTypes.Length)
                    Error(CompilerMessages.DelegateArgumentsCountMismatch, exprType, argTypes.Length, binding.ArgTypes.Length);

                for (var idx = 0; idx < argTypes.Length; idx++)
                {
                    var fromType = binding.ArgTypes[idx];
                    var toType = argTypes[idx];
                    if (!toType.IsExtendablyAssignableFrom(ctx.Resolver, fromType))
                        Error(binding.Arguments[idx], CompilerMessages.ArgumentTypeMismatch, fromType, toType);
                }
            }

            binding.InvocationSource = node;
        }

        #endregion

        #region Transform

        protected override NodeBase Expand(Context ctx, bool mustReturn)
        {
            var withCall = ctx.BindingOf<Binding>(this).WithCall;
            if (withCall == null)
                return base.Expand(ctx, mustReturn);

            // the member call is what gets compiled, in whichever shape it expands itself into:
            // it is the one that knows about omitted, variadic and partially applied arguments
            return withCall.Expand(ctx, mustReturn) ?? withCall;
        }

        internal override IEnumerable<NodeChild> GetChildren()
        {
            if (Expression is GetMemberNode)
            {
                var getMbr = Expression as GetMemberNode;
                if (getMbr.Expression != null)
                    yield return new NodeChild(getMbr.Expression);
            }
            else if (!(Expression is GetIdentifierNode))
            {
                yield return new NodeChild(Expression);
            }

            foreach (var curr in base.GetChildren())
                yield return curr;
        }

        /// <summary>
        /// The invoked expression is a name rather than a value, so what gets evaluated before the
        /// arguments is the receiver it hangs off - the object of a method call, or the delegate
        /// itself when the call is on an expression.
        /// </summary>
        private NodeBase Receiver
        {
            get
            {
                if (Expression is GetMemberNode member)
                    return member.Expression;

                return Expression is GetIdentifierNode ? null : Expression;
            }
        }

        internal override IReadOnlyList<NodeBase> Operands
        {
            get
            {
                var receiver = Receiver;
                if (receiver == null)
                    return base.Operands;

                var result = new List<NodeBase>(Arguments.Count + 1) {receiver};
                result.AddRange(Arguments);
                return result;
            }
        }

        internal override bool CanHoistOperand(int index)
        {
            if (Receiver == null)
                return base.CanHoistOperand(index);

            return index == 0 || base.CanHoistOperand(index - 1);
        }

        internal override NodeBase WithOperands(IReadOnlyList<NodeBase> operands)
        {
            var receiver = Receiver;
            if (receiver == null)
                return base.WithOperands(operands);

            var copy = (InvocationNode) base.WithOperands(operands.Skip(1).ToList());

            if (Expression is GetMemberNode member)
            {
                var rebuilt = member.Copy<GetMemberNode>();
                rebuilt.Expression = operands[0];
                copy.Expression = rebuilt;
            }
            else
            {
                copy.Expression = operands[0];
            }

            return copy;
        }

        #endregion

        #region Closures

        // the invokable expression is not among this node's children when it is an identifier or a
        // member access, so it has to be walked explicitly or the name it mentions goes unnoticed

        public override void AnalyzeClosures(Context ctx)
        {
            if (Expression is GetIdentifierNode || Expression is GetMemberNode)
                Expression.AnalyzeClosures(ctx);

            base.AnalyzeClosures(ctx);
        }

        public override void EmitClosureEntities(Context ctx)
        {
            if (Expression is GetIdentifierNode || Expression is GetMemberNode)
                Expression.EmitClosureEntities(ctx);

            base.EmitClosureEntities(ctx);
        }

        #endregion

        #region Emit

        protected override void EmitInternal(Context ctx, bool mustReturn)
        {
            var gen = ctx.CurrentMethod.Generator;
            var binding = ctx.BindingOf<Binding>(this);

            binding.InvocationSource?.EmitNodeForAccess(ctx, binding.Method.ConstrainedTo != null);

            if (binding.ArgTypes.Length > 0)
            {
                var destTypes = binding.Method.ArgumentTypes;
                for (var idx = 0; idx < binding.Arguments.Count; idx++)
                {
                    var arg = binding.Arguments[idx];

                    // binding has already checked that the argument is written the way the
                    // parameter is declared, so the parameter alone says how it is passed
                    var argRef = destTypes[idx].IsByRef;

                    var expr = argRef ? arg : Expr.Cast(arg, destTypes[idx].Materialize());
                    expr.Emit(ctx, true);
                }
            }

            var sourceType = binding.InvocationSource?.Resolve(ctx);
            var isVirt = sourceType is { IsValueType: false };
            gen.EmitCall(binding.Method.MethodInfo, isVirt, binding.Method.ConstrainedTo?.Materialize());

            // the call left a managed pointer on the stack, and what the expression stands for is
            // the value behind it
            var returnType = binding.Method.ReturnType;
            if (returnType.IsByRef)
                gen.EmitLoadFromPointer(returnType.ElementType.Materialize());
        }

        #endregion

        #region Helpers

        protected override InvocationNodeBase RecreateSelfWithArgs(IEnumerable<NodeBase> newArgs)
        {
            return new InvocationNode {Expression = Expression, Arguments = newArgs.ToList()};
        }

        #endregion

        #region Debug

        protected bool Equals(InvocationNode other)
        {
            return base.Equals(other)
                   && Equals(Expression, other.Expression);
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((InvocationNode) obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hashCode = base.GetHashCode();
                hashCode = (hashCode * 397) ^ (Expression != null ? Expression.GetHashCode() : 0);
                return hashCode;
            }
        }

        public override string ToString()
        {
            return string.Format("invoke({0}, args: {1})", Expression, string.Join(",", Arguments));
        }

        #endregion
    }
}

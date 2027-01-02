using System.Collections.Generic;
using Lens.Compiler;
using Lens.Resolver;
using Lens.SyntaxTree.Expressions.GetSet;
using Lens.Utils;

namespace Lens.SyntaxTree.ControlFlow
{
    /// <summary>
    /// A block in which the members of a value, or the static members of a type, can be named
    /// without saying what they are members of:
    ///
    ///     with new Cat () do          # the value itself is the result
    ///         Name = "Darla"
    ///
    ///     with kitty get Name.Length  # the value of the block is the result
    ///
    ///     with type RegexOptions get Multiline | Compiled
    ///
    /// The node does not rewrite its block. It hangs a frame on the block's scope, and every bare
    /// name bound inside asks the scope chain for a frame before it looks anywhere else - which is
    /// what makes nested blocks resolve from the innermost one outwards with no extra work.
    /// </summary>
    internal class WithNode : NodeBase
    {
        #region Binding

        /// <summary>
        /// What binding learned about this node.
        /// </summary>
        private class Binding
        {
            /// <summary>
            /// The frame the block is bound against.
            /// </summary>
            public WithFrame Frame;

            /// <summary>
            /// Whether the value lives in a variable the node invented, and so has to be put
            /// there before the block runs. False when the block works on a variable of the
            /// script directly.
            /// </summary>
            public bool OwnsTarget;
        }

        #endregion

        #region Fields

        /// <summary>
        /// The value whose members the block can name. Null when a type was given instead.
        /// </summary>
        public NodeBase Expression { get; set; }

        /// <summary>
        /// The type whose static members the block can name. Null when a value was given instead.
        /// </summary>
        public TypeSignature StaticType { get; set; }

        /// <summary>
        /// The statements of the block.
        /// </summary>
        public CodeBlockNode Body { get; set; }

        /// <summary>
        /// Whether the node produces the value of its block ('get') rather than the value the
        /// block was opened on ('do').
        /// </summary>
        public bool ReturnsBody { get; set; }

        #endregion

        #region Resolve

        protected override TypeEntry ResolveInternal(Context ctx, bool mustReturn)
        {
            var frame = ResolveFrame(ctx);

            // the frame is part of the block's scope from here on: it is there whenever the block
            // is entered, whichever pass enters it
            ctx.ScopeOf(Body).With = frame;

            if (!ReturnsBody)
                return frame.IsStatic ? TypeEntryCache.Of<UnitType>() : frame.Type;

            // a block nobody reads the value of is bound statement by statement while it is
            // transformed, so that one broken statement does not hide the rest
            if (!mustReturn)
                return TypeEntryCache.Of<UnitType>();

            var type = Body.Resolve(ctx);
            if (!type.IsLambdaType())
                return type;

            // a lambda literal the block ends with is the value of the whole expression, and
            // nothing around it can name a delegate for it to become any more: it settles into the
            // one its own signature describes, and the block is typed after that
            var settled = ctx.SettleLambda(Body.Statements.FindLast(x => !(x is IMetaNode)));
            ctx.SetExpressionType(Body, settled);
            return settled;
        }

        /// <summary>
        /// Works out what the block is opened on.
        /// </summary>
        private WithFrame ResolveFrame(Context ctx)
        {
            var binding = ctx.BindingOf<Binding>(this);

            if (StaticType != null)
            {
                var type = ctx.ResolveType(StaticType);
                CheckTypeInSafeMode(ctx, type);

                if (binding.Frame == null || binding.Frame.Type != type)
                    binding.Frame = new WithFrame(type, null);

                return binding.Frame;
            }

            var exprType = Expression.Resolve(ctx);
            ctx.CheckTypedExpression(Expression, exprType);

            // binding the node again must not leave the block reading one variable while the
            // value is stored into another
            if (binding.Frame != null && binding.Frame.Type == exprType)
                return binding.Frame;

            var existing = FindMutableStruct(ctx, exprType);
            binding.OwnsTarget = existing == null;

            // the variable is declared in the scope of the block itself: every name that reads
            // it is written there, and the block's frame is the one that gives it a slot
            var target = existing ?? ctx.ScopeOf(Body).DeclareImplicit(ctx, exprType, false);

            return binding.Frame = new WithFrame(exprType, target);
        }

        /// <summary>
        /// Returns the variable the block is opened on, when working on a copy of it would be
        /// wrong: a value type is copied by assignment, so a block that set the fields of the
        /// copy would leave the variable it was written about untouched.
        /// </summary>
        private Local FindMutableStruct(Context ctx, TypeEntry type)
        {
            if (!type.IsValueType)
                return null;

            if (!(Expression is GetIdentifierNode identifier) || identifier.Identifier == null)
                return null;

            // the name may itself be a member reached through an enclosing block
            if (ctx.FindWithFrame(identifier.Identifier) != null)
                return null;

            var local = ctx.Scope.FindLocal(identifier.Identifier);
            return local == null || local.IsImmutable ? null : local;
        }

        #endregion

        #region Transform

        public override void Transform(Context ctx, bool mustReturn)
        {
            if (Expression != null)
                TransformChild(ctx, new NodeChild(Expression, true), true);

            // a block whose value is read is bound as a whole, since its type is the answer. One
            // whose value is not read - every 'do' block - is bound a statement at a time, each of
            // them recovering on its own: an initializer is a list of assignments, and a mistake
            // in one of them says nothing about the rest
            if (ReturnsBody && !Resolve(ctx).IsVoid())
                TransformChild(ctx, new NodeChild(Body), mustReturn);
            else
                Body.Transform(ctx, false);
        }

        internal override IEnumerable<NodeChild> GetChildren()
        {
            if (Expression != null)
                yield return new NodeChild(Expression, true);

            // the value of a 'do' block is never read: the node answers with its argument
            yield return ReturnsBody
                ? new NodeChild(Body)
                : new NodeChild(Body, false);
        }

        #endregion

        #region Emit

        protected override void EmitInternal(Context ctx, bool mustReturn)
        {
            var binding = ctx.BindingOf<Binding>(this);
            var frame = binding.Frame;

            // whether anything is left on the stack is decided by the type the node was bound
            // with, which is what everything around it goes by
            var returns = !Resolve(ctx).IsVoid();

            if (binding.OwnsTarget)
                Expr.Set(frame.Target, Expression).Emit(ctx, false);

            if (ReturnsBody)
            {
                Body.Emit(ctx, returns);
                return;
            }

            Body.Emit(ctx, false);

            if (returns)
                Expr.Get(frame.Target).Emit(ctx, true);
        }

        #endregion

        #region Debug

        protected bool Equals(WithNode other)
        {
            return Equals(Expression, other.Expression)
                   && Equals(StaticType, other.StaticType)
                   && Equals(Body, other.Body)
                   && ReturnsBody == other.ReturnsBody;
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((WithNode) obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                var hashCode = Expression != null ? Expression.GetHashCode() : 0;
                hashCode = (hashCode * 397) ^ (StaticType != null ? StaticType.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Body != null ? Body.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ ReturnsBody.GetHashCode();
                return hashCode;
            }
        }

        public override string ToString()
        {
            var target = StaticType != null ? "type " + StaticType : Expression?.ToString();
            return $"with({target} {(ReturnsBody ? "get" : "do")} {Body})";
        }

        #endregion
    }
}

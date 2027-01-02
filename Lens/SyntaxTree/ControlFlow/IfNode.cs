using System;
using System.Collections.Generic;
using Lens.Compiler;
using Lens.Resolver;
using Lens.Translations;
using Lens.Utils;

namespace Lens.SyntaxTree.ControlFlow
{
    /// <summary>
    /// A conditional expression.
    /// </summary>
    internal class IfNode : NodeBase
    {
        #region Constructor

        public IfNode()
        {
            TrueAction = new CodeBlockNode();
        }

        #endregion

        #region Fields

        /// <summary>
        /// The condition.
        /// </summary>
        public NodeBase Condition { get; set; }

        /// <summary>
        /// The block of code to be executed if the condition is true.
        /// </summary>
        public CodeBlockNode TrueAction { get; set; }

        /// <summary>
        /// The block of code to be executed if the condition is false.
        /// </summary>
        public CodeBlockNode FalseAction { get; set; }

        #endregion

        #region Resolve

        protected override TypeEntry ResolveInternal(Context ctx, bool mustReturn)
        {
            if (!mustReturn || FalseAction == null)
                return TypeEntryCache.Of<UnitType>();

            var type = TrueAction.Resolve(ctx);
            var otherType = FalseAction.Resolve(ctx);

            return type.IsVoid() || otherType.IsVoid()
                ? TypeEntryCache.Of<UnitType>()
                : new[] {type, otherType}.GetMostCommonType(ctx.Resolver);
        }

        #endregion

        #region Transform

        internal override IEnumerable<NodeChild> GetChildren()
        {
            yield return new NodeChild(Condition, true);
            yield return new NodeChild(TrueAction);
            if (FalseAction != null)
                yield return new NodeChild(FalseAction);
        }

        protected override NodeBase Expand(Context ctx, bool mustReturn)
        {
            // the condition is checked here rather than while emitting, because an editor binds
            // the tree and never emits: a check that lives in EmitInternal is one the reader of
            // a half-written script never sees
            var condType = Condition.Resolve(ctx);
            if (!condType.IsExtendablyAssignableFrom(ctx.Resolver, TypeEntryCache.Of<bool>()))
                Error(Condition, CompilerMessages.ConditionTypeMismatch, condType);

            return base.Expand(ctx, mustReturn);
        }

        #endregion

        #region Emit

        protected override void EmitInternal(Context ctx, bool mustReturn)
        {
            var gen = ctx.CurrentMethod.Generator;

            if (Condition.IsConstant && ctx.UnrollConstants)
            {
                // result is known at compile time: just emit the corresponding branch's code
                var node = Condition.ConstantValue ? (NodeBase) TrueAction : FalseAction;
                if (node != null)
                {
                    var nodeType = node.Resolve(ctx);
                    var desiredType = Resolve(ctx);
                    if (!nodeType.IsVoid() && !desiredType.IsVoid())
                        node = Expr.Cast(node, desiredType.Materialize());

                    node.Emit(ctx, mustReturn);
                    if (!mustReturn && !node.Resolve(ctx).IsVoid())
                        gen.EmitPop();
                }

                return;
            }

            var endLabel = gen.DefineLabel();
            var falseLabel = gen.DefineLabel();

            Expr.Cast(Condition, typeof(bool)).Emit(ctx, true);
            if (FalseAction == null)
            {
                // if (...) { ... }
                gen.EmitBranchFalse(endLabel);
                TrueAction.Emit(ctx, mustReturn);

                // a condition without an alternative has no value, so the one its block was asked
                // to leave behind is dropped. A block that was not asked leaves nothing
                if (mustReturn && !TrueAction.Resolve(ctx).IsVoid())
                    gen.EmitPop();

                gen.MarkLabel(endLabel);
            }
            else
            {
                // if (...) { ... } else { ... }
                gen.EmitBranchFalse(falseLabel);
                EmitBranch(ctx, TrueAction, mustReturn);
                gen.EmitJump(endLabel);

                gen.MarkLabel(falseLabel);
                EmitBranch(ctx, FalseAction, mustReturn);

                gen.MarkLabel(endLabel);
            }
        }

        /// <summary>
        /// Emits one branch of the condition (true or false).
        /// </summary>
        private void EmitBranch(Context ctx, NodeBase branch, bool mustReturn)
        {
            var desiredType = Resolve(ctx);
            mustReturn &= !desiredType.IsVoid();
            var branchType = branch.Resolve(ctx, mustReturn);

            if (!branchType.IsVoid() && !desiredType.IsVoid())
                branch = Expr.Cast(branch, desiredType.Materialize());

            branch.Emit(ctx, mustReturn);
        }

        #endregion

        #region Debug

        protected bool Equals(IfNode other)
        {
            return Equals(Condition, other.Condition)
                && Equals(TrueAction, other.TrueAction)
                && Equals(FalseAction, other.FalseAction);
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((IfNode) obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hashCode = (Condition != null ? Condition.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (TrueAction != null ? TrueAction.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (FalseAction != null ? FalseAction.GetHashCode() : 0);
                return hashCode;
            }
        }

        #endregion
    }
}
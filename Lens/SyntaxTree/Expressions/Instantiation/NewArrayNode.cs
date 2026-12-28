using System;
using System.Collections.Generic;
using System.Linq;
using Lens.Compiler;
using Lens.Resolver;
using Lens.Translations;
using Lens.Utils;

namespace Lens.SyntaxTree.Expressions.Instantiation
{
    /// <summary>
    /// A node representing a new array declaration.
    /// </summary>
    internal class NewArrayNode : CollectionNodeBase<NodeBase>
    {
        #region Fields

        /// <summary>
        /// Common type inferred from all items' actual types.
        /// </summary>
        private TypeEntry _itemType;

        #endregion

        #region Resolve

        protected override TypeEntry ResolveInternal(Context ctx, bool mustReturn)
        {
            if (Expressions.Count == 0)
                Error(CompilerMessages.ArrayEmpty);

            _itemType = ResolveItemType(Expressions, ctx);

            if (_itemType.Is<NullType>())
                Error(CompilerMessages.ArrayTypeUnknown);

            // every element is checked here rather than while emitting, because an editor binds
            // the tree and never emits: a check that lives in EmitInternal is one the reader of a
            // half-written script never sees
            foreach (var curr in Expressions)
            {
                var currType = ctx.CheckTypedExpression(curr, allowNull: true);

                if (!_itemType.IsExtendablyAssignableFrom(ctx.Resolver, currType))
                    Error(curr, CompilerMessages.ArrayElementTypeMismatch, currType, _itemType);
            }

            return _itemType.MakeArray(ctx.Resolver);
        }

        public override void ApplyTargetType(Context ctx, TypeEntry targetType)
        {
            var itemType = targetType.IsVectorArray ? targetType.ElementType : GetSequenceItemType(targetType);
            if (itemType == null)
                return;

            foreach (var curr in Expressions)
                EnsureLambdaInferred(ctx, curr, itemType);
        }

        #endregion

        #region Transform

        internal override IEnumerable<NodeChild> GetChildren()
        {
            return Expressions.Select((expr, i) => new NodeChild(expr));
        }

        internal override IReadOnlyList<NodeBase> Operands => Expressions;

        internal override NodeBase WithOperands(IReadOnlyList<NodeBase> operands)
        {
            var copy = Copy<NewArrayNode>();
            copy.Expressions = operands.ToList();
            return copy;
        }

        #endregion

        #region Emit

        protected override void EmitInternal(Context ctx, bool mustReturn)
        {
            var gen = ctx.CurrentMethod.Generator;
            var tmpVar = ctx.Scope.DeclareImplicit(ctx, Resolve(ctx), true);

            // create array
            var count = Expressions.Count;
            gen.EmitConstant(count);
            gen.EmitCreateArray(_itemType.Materialize());
            gen.EmitSaveLocal(tmpVar.LocalBuilder);

            for (var idx = 0; idx < count; idx++)
            {
                gen.EmitLoadLocal(tmpVar.LocalBuilder);
                gen.EmitConstant(idx);

                var cast = Expr.Cast(Expressions[idx], _itemType.Materialize());

                if (_itemType.IsValueType)
                {
                    gen.EmitLoadIndex(_itemType.Materialize(), true);
                    cast.Emit(ctx, true);
                    gen.EmitSaveObject(_itemType.Materialize());
                }
                else
                {
                    cast.Emit(ctx, true);
                    gen.EmitSaveIndex(_itemType.Materialize());
                }
            }

            gen.EmitLoadLocal(tmpVar.LocalBuilder);
        }

        #endregion

        #region Debug

        public override string ToString()
        {
            return string.Format("array({0})", string.Join(";", Expressions));
        }

        #endregion
    }
}
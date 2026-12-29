using System;
using Lens.Compiler;
using Lens.Resolver;

namespace Lens.SyntaxTree.Operators.TypeBased
{
    /// <summary>
    /// Checks if the object is of given type.
    /// </summary>
    internal class IsOperatorNode : TypeCheckOperatorNodeBase
    {
        #region Resolve

        protected override TypeEntry ResolveInternal(Context ctx, bool mustReturn = true)
        {
            // the type is needed no sooner than the check is emitted, but an editor never emits,
            // and has to report what is wrong with the type all the same
            if (Type == null)
                CheckTypeInSafeMode(ctx, ctx.ResolveType(TypeSignature));

            return TypeEntryCache.Of<bool>();
        }

        #endregion

        #region Emit

        protected override void EmitInternal(Context ctx, bool mustReturn)
        {
            var gen = ctx.CurrentMethod.Generator;

            var exprType = Expression.Resolve(ctx);
            var desiredType = Type ?? ctx.ResolveType(TypeSignature);

            CheckTypeInSafeMode(ctx, desiredType);

            // types are identical
            if (exprType == desiredType)
            {
                gen.EmitConstant(true);
                return;
            }

            // valuetype can only be cast to object
            if (exprType.IsValueType)
            {
                gen.EmitConstant(desiredType.Is<object>());
                return;
            }

            Expression.Emit(ctx, true);

            // check if not null
            if (desiredType.Is<object>())
            {
                gen.EmitNull();
                gen.EmitCompareEqual();
                gen.EmitConstant(false);
                gen.EmitCompareEqual();
            }
            else
            {
                gen.EmitCast(desiredType.Materialize(), false);
                gen.EmitNull();
                gen.EmitCompareGreater(false);
            }
        }

        #endregion
    }
}
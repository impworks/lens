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
    /// A node representing a new tuple declaration.
    /// </summary>
    internal class NewTupleNode : CollectionNodeBase<NodeBase>
    {
        #region Fields

        /// <summary>
        /// List of tuple item types.
        /// </summary>
        private TypeEntry[] _types;

        #endregion

        #region Resolve

        protected override TypeEntry ResolveInternal(Context ctx, bool mustReturn)
        {
            if (Expressions.Count == 0)
                Error(CompilerMessages.TupleNoArgs);

            if (Expressions.Count > 8)
                Error(CompilerMessages.TupleTooManyArgs);

            var types = new List<TypeEntry>();
            foreach (var curr in Expressions)
            {
                types.Add(ctx.CheckTypedExpression(curr));
            }

            _types = types.ToArray();
            return TypeEntryCache.Of(FunctionalHelper.CreateTupleType(TypeEntry.Materialize(_types)));
        }

        public override void ApplyTargetType(Context ctx, TypeEntry targetType)
        {
            if (!targetType.IsTupleType())
                return;

            var itemTypes = targetType.GenericArguments;
            if (itemTypes.Length != Expressions.Count)
                return;

            for (var idx = 0; idx < itemTypes.Length; idx++)
                EnsureLambdaInferred(ctx, Expressions[idx], itemTypes[idx]);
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
            var copy = Copy<NewTupleNode>();
            copy.Expressions = operands.ToList();
            return copy;
        }

        #endregion

        #region Emit

        protected override void EmitInternal(Context ctx, bool mustReturn)
        {
            var tupleType = Resolve(ctx);

            var gen = ctx.CurrentMethod.Generator;

            foreach (var curr in Expressions)
                curr.Emit(ctx, true);

            var ctor = ctx.ResolveConstructor(tupleType, _types);
            gen.EmitCreateObject(ctor.ConstructorInfo);
        }

        #endregion

        #region Debug

        public override string ToString()
        {
            return string.Format("tuple({0})", string.Join(";", Expressions));
        }

        #endregion
    }
}
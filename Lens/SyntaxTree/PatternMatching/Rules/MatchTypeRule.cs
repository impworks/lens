using System;
using System.Collections.Generic;
using System.Reflection.Emit;
using Lens.Compiler;
using Lens.Compiler.Entities;
using Lens.Resolver;
using Lens.Translations;
using Lens.Utils;

namespace Lens.SyntaxTree.PatternMatching.Rules
{
    /// <summary>
    /// Checks if the expression is of a specified type and applies a pattern to its label.
    /// </summary>
    internal class MatchTypeRule : MatchRuleBase
    {
        #region Fields

        /// <summary>
        /// Type signature.
        /// </summary>
        public TypeSignature Identifier;

        /// <summary>
        /// Nested rule of the label.
        /// </summary>
        public MatchRuleBase LabelRule;

        /// <summary>
        /// The actual type.
        /// </summary>
        private TypeEntry _type;

        #endregion

        #region Resolve

        public override IEnumerable<PatternNameBinding> Resolve(Context ctx, TypeEntry expressionType)
        {
            var typeEntity = ctx.FindType(Identifier.FullSignature);
            if (typeEntity == null || (!typeEntity.Kind.IsAnyOf(TypeEntityKind.Type, TypeEntityKind.TypeLabel)))
                Error(Identifier, CompilerMessages.PatternNotValidType, Identifier.FullSignature);

            _type = ctx.ResolvePatternType(typeEntity, expressionType);
            ctx.CheckObsolete(Identifier, _type);

            if (!_type.IsExtendablyAssignableFrom(ctx.Resolver, expressionType) && !expressionType.IsExtendablyAssignableFrom(ctx.Resolver, _type))
                Error(CompilerMessages.PatternTypeMatchImpossible, _type, expressionType);

            try
            {
                // the tag of a generic label is typed in terms of the label's own parameters,
                // so it is read off the constructed type rather than off the definition
                var field = ctx.ResolveField(_type, "Tag");
                return LabelRule.Resolve(ctx, field.FieldType);
            }
            catch (KeyNotFoundException)
            {
                Error(CompilerMessages.PatternTypeNoTag, Identifier.FullSignature);
                return NoBindings();
            }
        }

        #endregion

        #region Transform

        public override IEnumerable<NodeBase> Expand(Context ctx, NodeBase expression, Label nextStatement)
        {
            // no need for temporary variable: field access is idempotent
            // the entry rather than the Type behind it: materializing a declared type is what
            // forces its builder into being, and binding must not do that
            yield return MakeJumpIf(
                nextStatement,
                Expr.Not(
                    Expr.Is(expression, _type)
                )
            );

            var rules = LabelRule.Expand(
                ctx,
                Expr.GetMember(
                    Expr.Cast(expression, _type),
                    "Tag"
                ),
                nextStatement
            );

            foreach (var rule in rules)
                yield return rule;
        }

        #endregion

        #region Equality members

        protected bool Equals(MatchTypeRule other)
        {
            return Equals(Identifier, other.Identifier) && Equals(LabelRule, other.LabelRule);
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != this.GetType()) return false;
            return Equals((MatchTypeRule) obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return ((Identifier != null ? Identifier.GetHashCode() : 0) * 397) ^ (LabelRule != null ? LabelRule.GetHashCode() : 0);
            }
        }

        #endregion
    }
}
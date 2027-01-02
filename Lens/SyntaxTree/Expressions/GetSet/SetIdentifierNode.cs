using System;
using System.Collections.Generic;
using Lens.Compiler;
using Lens.Resolver;
using Lens.Translations;
using Lens.Utils;

namespace Lens.SyntaxTree.Expressions.GetSet
{
    /// <summary>
    /// A node representing read access to a local variable or a function.
    /// </summary>
    internal class SetIdentifierNode : IdentifierNodeBase
    {
        #region Constructor

        public SetIdentifierNode(string identifier = null)
        {
            Identifier = identifier;
        }

        #endregion

        #region Fields

        /// <summary>
        /// A flag indicating that assignment to a constant variable is legal
        /// because it's being instantiated.
        /// </summary>
        public bool IsInitialization { get; set; }

        /// <summary>
        /// Value to be assigned.
        /// </summary>
        public NodeBase Value { get; set; }

        /// <summary>
        /// Global property reference (if resolved).
        /// </summary>
        private GlobalPropertyInfo _property;

        /// <summary>
        /// The member assignment this node stands for (if an enclosing 'with' block claims the name).
        /// </summary>
        private SetMemberNode _withMember;

        #endregion

        #region Resolve

        protected override TypeEntry ResolveInternal(Context ctx, bool mustReturn)
        {
            if (Identifier == "_")
                Error(CompilerMessages.UnderscoreNameUsed);

            // member of whatever an enclosing 'with' block was opened on
            _withMember = null;
            var frame = Local == null ? ctx.FindWithFrame(Identifier) : null;
            if (frame != null)
            {
                _withMember = frame.CreateSetter(this, Identifier, Value);
                ctx.RecordWithReference(this, frame, Identifier);

                return _withMember.Resolve(ctx, mustReturn);
            }

            var nameInfo = Local ?? ctx.Scope.FindLocal(Identifier);
            if (nameInfo != null)
            {
                // an assignment names the variable just as a read does
                if (Identifier != null)
                    nameInfo.Reference(this);

                if (nameInfo.IsImmutable && !IsInitialization)
                    Error(CompilerMessages.IdentifierIsConstant, Identifier);
            }
            else
            {
                try
                {
                    _property = ctx.ResolveGlobalProperty(Identifier);

                    if (!_property.HasSetter)
                        Error(CompilerMessages.GlobalPropertyNoSetter, Identifier);
                }
                catch (KeyNotFoundException)
                {
                    if (ctx.Scope.IsFaulted(Identifier))
                        AbortQuietly(CompilerMessages.VariableNotFound, Identifier);

                    Error(CompilerMessages.VariableNotFound, Identifier);
                }
            }

            // a name whose type is still being worked out has no type to check against yet: this
            // assignment is one of the things that decides it
            if (nameInfo != null && nameInfo.IsTypeDeferred)
            {
                try
                {
                    var assignedType = Value.Resolve(ctx);
                    ctx.CheckTypedExpression(Value, assignedType, true);
                    nameInfo.ContributeType(ctx.Resolver, assignedType);
                }
                catch (LensCompilerException)
                {
                    // the value has no type, so it contributes none: remember that, or the read
                    // that finds the name still without a type would report a mistake of its own
                    // on top of the one that has just been reported here
                    nameInfo.FaultType();
                    throw;
                }

                return base.ResolveInternal(ctx, mustReturn);
            }

            var destType = nameInfo != null ? nameInfo.Type : TypeEntryCache.Of(_property.PropertyType);
            EnsureLambdaInferred(ctx, Value, destType);

            var exprType = Value.Resolve(ctx);
            ctx.CheckTypedExpression(Value, exprType, true);

            if (!destType.IsExtendablyAssignableFrom(ctx.Resolver, exprType))
            {
                Error(
                    nameInfo != null ? CompilerMessages.IdentifierTypeMismatch : CompilerMessages.GlobalPropertyTypeMismatch,
                    exprType,
                    destType
                );
            }

            return base.ResolveInternal(ctx, mustReturn);
        }

        #endregion

        #region Transform

        protected override NodeBase Expand(Context ctx, bool mustReturn)
        {
            return _withMember ?? base.Expand(ctx, mustReturn);
        }

        internal override IEnumerable<NodeChild> GetChildren()
        {
            yield return new NodeChild(Value, true);
        }

        internal override IReadOnlyList<NodeBase> Operands => new[] {Value};

        internal override NodeBase WithOperands(IReadOnlyList<NodeBase> operands)
        {
            var copy = Copy<SetIdentifierNode>();
            copy.Value = operands[0];
            return copy;
        }

        #endregion

        #region Emit

        protected override void EmitInternal(Context ctx, bool mustReturn)
        {
            var gen = ctx.CurrentMethod.Generator;
            var type = Value.Resolve(ctx).Materialize();

            if (_property != null)
            {
                var cast = Expr.Cast(Value, type);
                if (_property.SetterMethod != null)
                {
                    cast.Emit(ctx, true);
                    gen.EmitCall(_property.SetterMethod.MethodInfo);
                }
                else
                {
                    var method = typeof(GlobalPropertyHelper).GetMethod("Set").MakeGenericMethod(type);

                    gen.EmitConstant(ctx.ContextId);
                    gen.EmitConstant(_property.PropertyId);
                    Expr.Cast(Value, type).Emit(ctx, true);
                    gen.EmitCall(method);
                }
            }
            else
            {
                var nameInfo = Local ?? ctx.Scope.FindLocal(Identifier);
                if (nameInfo != null)
                {
                    if (nameInfo.IsClosured)
                        EmitSetClosured(ctx, nameInfo);
                    else
                        EmitSetLocal(ctx, nameInfo);
                }
            }
        }

        /// <summary>
        /// Assigns an ordinary local variable.
        /// </summary>
        private void EmitSetLocal(Context ctx, Local name)
        {
            var gen = ctx.CurrentMethod.Generator;

            var castNode = Expr.Cast(Value, name.Type);

            if (!name.IsRefArgument)
            {
                castNode.Emit(ctx, true);
                if (name.ArgumentId.HasValue)
                    gen.EmitSaveArgument(name.ArgumentId.Value);
                else
                    gen.EmitSaveLocal(name.LocalBuilder);
            }
            else
            {
                gen.EmitLoadArgument(name.ArgumentId.Value);
                castNode.Emit(ctx, true);
                gen.EmitSaveObject(name.Type.Materialize());
            }
        }

        /// <summary>
        /// Assigns a closured variable in the closure it has been declared in.
        /// </summary>
        private void EmitSetClosured(Context ctx, Local name)
        {
            var gen = ctx.CurrentMethod.Generator;

            var closureType = ctx.Scope.EmitClosureInstance(ctx, name);

            Expr.Cast(Value, name.Type).Emit(ctx, true);

            var clsField = ctx.ResolveField(closureType, name.ClosureFieldName);
            gen.EmitSaveField(clsField.FieldInfo);
        }

        #endregion

        #region Debug

        protected bool Equals(SetIdentifierNode other)
        {
            return base.Equals(other) && Equals(Value, other.Value);
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((SetIdentifierNode) obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return (base.GetHashCode() * 397) ^ (Value != null ? Value.GetHashCode() : 0);
            }
        }

        public override string ToString()
        {
            return string.Format("set({0} = {1})", Identifier, Value);
        }

        #endregion
    }
}
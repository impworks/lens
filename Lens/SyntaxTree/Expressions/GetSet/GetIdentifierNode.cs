using System;
using System.Collections.Generic;
using System.Linq;
using Lens.Compiler;
using Lens.Compiler.Entities;
using Lens.Resolver;
using Lens.Translations;

namespace Lens.SyntaxTree.Expressions.GetSet
{
    /// <summary>
    /// A node representing read access to a local variable or a function.
    /// </summary>
    internal class GetIdentifierNode : IdentifierNodeBase, IPointerProvider
    {
        #region Constructor

        public GetIdentifierNode(string identifier = null)
        {
            Identifier = identifier;
        }

        #endregion

        #region Fields

        /// <summary>
        /// Cached method reference (if the identifier represents it).
        /// </summary>
        private MethodEntity _method;

        /// <summary>
        /// Cached global property reference (if the identifier represents it).
        /// </summary>
        private GlobalPropertyInfo _property;

        /// <summary>
        /// Cached local reference (if the identifier represents it and the local is a constant).
        /// </summary>
        private Local _localConstant;

        /// <summary>
        /// Cached algebraic type reference (if the identifier represents it).
        /// </summary>
        private TypeEntry _labelType;

        /// <summary>
        /// The member read this name stands for (if an enclosing 'with' block claims the name).
        /// </summary>
        private GetMemberNode _withMember;

        /// <summary>
        /// Explicit type arguments for a generic function or an untagged generic label, if any.
        /// </summary>
        public List<TypeSignature> TypeHints { get; set; }

        public bool RefArgumentRequired { get; set; }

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
                _withMember = frame.CreateGetter(this, Identifier, TypeHints);
                _withMember.RefArgumentRequired = RefArgumentRequired;

                ctx.RecordWithReference(this, frame, Identifier);

                return _withMember.Resolve(ctx, mustReturn);
            }

            // local variable
            var local = Local ?? ctx.Scope.FindLocal(Identifier);
            if (local != null)
            {
                // record the use, so that the declaration knows every place that names it
                if (Identifier != null)
                    local.Reference(this);

                // an immutable local has no storage a callee could write back into: this is checked
                // here rather than at emission, so that an editor - which binds but never emits -
                // reports it too
                if (local.IsImmutable && RefArgumentRequired)
                    Error(CompilerMessages.ConstantByRef);

                // only local constants are cached
                // because mutable variables could be closured later on
                if (local.IsConstant && local.IsImmutable && ctx.UnrollConstants)
                    _localConstant = local;

                // reading the name is what settles a type that was still being worked out: every
                // assignment that could widen it was written before this, and has been bound
                local.SealType();

                return local.Type;
            }

            // static function declared in the script
            try
            {
                // a generic function is not a value: nothing here settles its type arguments, and
                // a pointer to a method that still has open ones is not something the runtime can
                // be handed - the assembly it lands in fails to load at all
                var candidates = ctx.MainType.ResolveMethodGroup(Identifier).Where(m => !m.IsGeneric).ToArray();
                if (candidates.Length == 0)
                    Error(CompilerMessages.GenericFunctionAsValue, Identifier);

                var methods = SelectOverload(ctx, candidates);
                if (methods.Length > 1)
                    Error(CompilerMessages.FunctionInvocationAmbiguous, Identifier);

                _method = methods[0];
                ctx.CheckObsolete(this, _method);

                return TypeEntryCache.Of(FunctionalHelper.CreateFuncType(_method.ReturnType.Materialize(), TypeEntry.Materialize(_method.GetArgumentTypes(ctx))));
            }
            catch (KeyNotFoundException)
            {
            }

            // algebraic type without a constructor
            var type = ctx.FindType(Identifier);
            if (type != null && type.Kind == TypeEntityKind.TypeLabel)
            {
                try
                {
                    type.ResolveConstructor(new TypeEntry[0]);

                    var hints = TypeHints ?? new List<TypeSignature>();
                    if (type.IsGeneric)
                    {
                        // an untagged label carries no value from which the type arguments could be
                        // inferred, so they have to be spelled out: None<int>
                        if (hints.Count == 0 || hints.Any(x => x.FullSignature == "_"))
                            Error(CompilerMessages.GenericLabelTypeArgsRequired, type.Name, type.ParentSignature.Name);

                        _labelType = ctx.ResolveType(new TypeSignature(Identifier, hints.ToArray()));
                    }
                    else
                    {
                        if (hints.Count > 0)
                            Error(CompilerMessages.GenericTypeArgCountMismatch, type.Name, 0, hints.Count);

                        _labelType = type.TypeInfo;
                    }

                    ctx.CheckObsolete(this, _labelType);
                    return _labelType;
                }
                catch (KeyNotFoundException)
                {
                }
            }

            // global property
            try
            {
                _property = ctx.ResolveGlobalProperty(Identifier);

                // checked here rather than while emitting, because an editor binds the tree and
                // never emits: a check that lives in EmitInternal is one the reader never sees
                if (!_property.HasGetter)
                    Error(CompilerMessages.GlobalPropertyNoGetter, Identifier);

                return TypeEntryCache.Of(_property.PropertyType);
            }
            catch (KeyNotFoundException)
            {
                if (ctx.Scope.IsFaulted(Identifier))
                    AbortQuietly(CompilerMessages.IdentifierNotFound, Identifier);

                Error(CompilerMessages.IdentifierNotFound, Identifier);
            }

            return TypeEntryCache.Of<UnitType>();
        }

        /// <summary>
        /// Narrows a group of overloads down to the one the type arguments name.
        ///
        /// The arguments of a function referred to by name rather than called are its argument
        /// types, not generic ones: there is no call here for an overload to be inferred from, so
        /// 'foo&lt;_&gt;' is how the one-argument foo is named - exactly as 'int::Parse &lt;_&gt;'
        /// names one of Parse's overloads. An underscore stands for any type.
        /// </summary>
        private MethodEntity[] SelectOverload(Context ctx, MethodEntity[] methods)
        {
            if (TypeHints == null || TypeHints.Count == 0)
                return methods;

            var hints = TypeHints.Select(x => x.FullSignature == "_" ? null : ctx.ResolveType(x)).ToArray();
            var result = methods.Where(m => MatchesHints(ctx, hints, m)).ToArray();

            if (result.Length == 0)
                Error(CompilerMessages.FunctionNotFound, Identifier);

            return result;
        }

        /// <summary>
        /// Checks whether a function's arguments are the ones the type arguments spell out.
        /// </summary>
        private static bool MatchesHints(Context ctx, TypeEntry[] hints, MethodEntity method)
        {
            var args = method.GetArgumentTypes(ctx);
            if (args.Length != hints.Length)
                return false;

            return !args.Where((arg, idx) => !ReferenceEquals(hints[idx], null) && arg != hints[idx]).Any();
        }

        #endregion

        #region Transform

        protected override NodeBase Expand(Context ctx, bool mustReturn)
        {
            if (_withMember != null)
                return _withMember;

            if (_labelType != null)
                return Expr.New(_labelType);

            if (_localConstant != null && !ctx.IsPointerRequired(this) && !RefArgumentRequired)
                return Expr.Constant(_localConstant.ConstantValue);

            return base.Expand(ctx, mustReturn);
        }

        #endregion

        #region Emit

        protected override void EmitInternal(Context ctx, bool mustReturn)
        {
            var resultType = Resolve(ctx);

            var gen = ctx.CurrentMethod.Generator;

            // local name is not cached because it can be closured.
            // if the identifier is actually a local constant, the 'compile' method is not invoked at all
            var local = Local ?? ctx.Scope.FindLocal(Identifier);
            if (local != null)
            {
                if (local.IsClosured)
                    EmitGetClosured(ctx, local);
                else
                    EmitGetLocal(ctx, local);

                return;
            }

            // load pointer to global function
            if (_method != null)
            {
                var ctor = ctx.ResolveConstructor(resultType, new[] {TypeEntryCache.Of<object>(), TypeEntryCache.Of<IntPtr>()});

                gen.EmitNull();
                gen.EmitLoadFunctionPointer(_method.MethodInfo);
                gen.EmitCreateObject(ctor.ConstructorInfo);

                return;
            }

            // get a property value
            if (_property != null)
            {
                var id = _property.PropertyId;
                var type = _property.PropertyType;
                if (_property.GetterMethod != null)
                {
                    gen.EmitCall(_property.GetterMethod.MethodInfo);
                }
                else
                {
                    var method = typeof(GlobalPropertyHelper).GetMethod("Get").MakeGenericMethod(type);
                    gen.EmitConstant(ctx.ContextId);
                    gen.EmitConstant(id);
                    gen.EmitCall(method);
                }
                return;
            }

            Error(CompilerMessages.IdentifierNotFound, Identifier);
        }

        /// <summary>
        /// Gets a closured variable from the closure it has been declared in.
        /// </summary>
        private void EmitGetClosured(Context ctx, Local name)
        {
            var gen = ctx.CurrentMethod.Generator;

            var closureType = ctx.Scope.EmitClosureInstance(ctx, name);

            var clsField = ctx.ResolveField(closureType, name.ClosureFieldName);
            gen.EmitLoadField(clsField.FieldInfo, ctx.IsPointerRequired(this) || RefArgumentRequired);
        }

        /// <summary>
        /// Gets a local variable from current scope.
        /// </summary>
        private void EmitGetLocal(Context ctx, Local name)
        {
            var gen = ctx.CurrentMethod.Generator;
            var ptr = ctx.IsPointerRequired(this) || RefArgumentRequired;

            if (name.ArgumentId.HasValue)
            {
                gen.EmitLoadArgument(name.ArgumentId.Value, ptr);
                if (name.IsRefArgument && !ptr)
                    gen.EmitLoadFromPointer(name.Type.Materialize());
            }
            else
            {
                gen.EmitLoadLocal(name.LocalBuilder, ptr);
            }
        }

        #endregion

        #region Constant unroll

        public override bool IsConstant => _localConstant != null;
        public override dynamic ConstantValue => _localConstant != null ? _localConstant.ConstantValue : base.ConstantValue;

        #endregion

        #region Debug

        protected bool Equals(GetIdentifierNode other)
        {
            return base.Equals(other)
                   && RefArgumentRequired.Equals(other.RefArgumentRequired);
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((GetIdentifierNode) obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                var hash = base.GetHashCode();
                hash = (hash * 397) ^ RefArgumentRequired.GetHashCode();
                return hash;
            }
        }

        public override string ToString()
        {
            return $"get({Identifier})";
        }

        #endregion
    }
}
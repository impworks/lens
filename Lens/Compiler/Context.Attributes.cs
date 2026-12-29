using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Lens.Compiler.Entities;
using Lens.Resolver;
using Lens.SyntaxTree;
using Lens.SyntaxTree.Declarations;
using Lens.SyntaxTree.Expressions.GetSet;
using Lens.SyntaxTree.Literals;
using Lens.SyntaxTree.Operators.TypeBased;
using Lens.Translations;

namespace Lens.Compiler
{
    /// <summary>
    /// Binding the attributes written above the script's declarations.
    /// </summary>
    internal partial class Context
    {
        #region Fields

        /// <summary>
        /// The attributes read so far, waiting for the whole script to have been read: the name of
        /// one may depend on a 'use' or a type alias, neither of which has to come first.
        /// </summary>
        private readonly List<Action> _pendingAttributes = new List<Action>();

        #endregion

        #region Methods

        /// <summary>
        /// Schedules the attributes of a declaration for binding.
        /// </summary>
        /// <param name="nodes">The attributes, or null if there are none.</param>
        /// <param name="target">What the declaration is to the CLR.</param>
        /// <param name="apply">Receives the bound attributes, and what they say about obsolescence.</param>
        private void DeclareAttributes(List<AttributeNode> nodes, AttributeTargets target, Action<List<AttributeEntity>, ObsoleteInfo> apply)
        {
            if (nodes == null || nodes.Count == 0)
                return;

            _pendingAttributes.Add(() =>
                {
                    var attributes = new List<AttributeEntity>();
                    foreach (var curr in nodes)
                        WithRecovery(() => attributes.Add(BindAttribute(curr, target, attributes)));

                    var obsolete = attributes.FirstOrDefault(x => x.Type.Is<ObsoleteAttribute>());
                    apply(attributes, obsolete == null ? null : new ObsoleteInfo((ObsoleteAttribute) obsolete.Constructor.Invoke(obsolete.Arguments)));
                }
            );
        }

        /// <summary>
        /// Binds every attribute of the script.
        ///
        /// This comes before any signature or body is bound, because whether a declaration is
        /// obsolete has to be known by the time something refers to it.
        /// </summary>
        private void ProcessAttributes()
        {
            var blockingBefore = BlockingErrorCount;

            foreach (var curr in _pendingAttributes)
                curr();

            // a declaration means the same thing without the attribute that did not bind
            _harmlessErrorCount += BlockingErrorCount - blockingBefore;

            _pendingAttributes.Clear();
        }

        /// <summary>
        /// Resolves the type, the constructor and the arguments of an attribute.
        /// </summary>
        private AttributeEntity BindAttribute(AttributeNode node, AttributeTargets target, List<AttributeEntity> previous)
        {
            var type = ResolveAttributeType(node.Name);

            if (!IsTypeAllowed(type))
                Error(node.Name, CompilerMessages.SafeModeIllegalType, type.FullName);

            var usage = UsageOf(type.Materialize());
            if ((usage.ValidOn & target) == 0)
                Error(node.Name, CompilerMessages.AttributeTargetMismatch, type, usage.ValidOn);

            if (!usage.AllowMultiple && previous.Any(x => x.Type == type))
                Error(node.Name, CompilerMessages.AttributeDuplicated, type);

            // '@Foo ()' is as good a way of passing nothing as '@Foo' is
            var nodes = node.Arguments.Count == 1 && node.Arguments[0] is UnitNode
                ? new List<NodeBase>()
                : node.Arguments;

            var values = new object[nodes.Count];
            var types = new TypeEntry[nodes.Count];
            for (var idx = 0; idx < values.Length; idx++)
                values[idx] = EvaluateAttributeArgument(nodes[idx], out types[idx]);

            var members = new List<KeyValuePair<MemberInfo, object>>();
            foreach (var curr in node.NamedArguments)
            {
                if (members.Any(x => x.Key.Name == curr.Name))
                    Error(curr.NameLocation, CompilerMessages.AttributeMemberDuplicated, curr.Name);

                members.Add(BindAttributeMember(type, curr));
            }

            try
            {
                var ctor = ResolveConstructor(type, types);
                if (!ctor.ArgumentTypes.All(x => IsAttributeValueType(x.Materialize())))
                    throw new KeyNotFoundException();

                CheckObsolete(node.Name, ctor);

                return new AttributeEntity(type, ctor.ConstructorInfo, MakeAttributeArguments(ctor, values), members);
            }
            catch (AmbiguousMatchException)
            {
                Error(node, CompilerMessages.AttributeConstructorAmbiguous, type);
            }
            catch (Exception ex) when (ex is KeyNotFoundException || ex is InvalidCastException || ex is OverflowException)
            {
                Error(node, CompilerMessages.AttributeConstructorNotFound, type);
            }

            return null;
        }

        /// <summary>
        /// Whether a script could write an attribute above any of the given targets: it is allowed
        /// there, and at least one of its constructors takes nothing but constants.
        /// </summary>
        internal static bool IsAttributeApplicable(Type type, AttributeTargets targets)
        {
            return IsConcreteAttribute(type)
                   && !type.ContainsGenericParameters
                   && (UsageOf(type).ValidOn & targets) != 0
                   && type.GetConstructors().Any(x => x.GetParameters().All(p => IsAttributeValueType(p.ParameterType)));
        }

        /// <summary>
        /// Whether a type is an attribute that can be created.
        /// </summary>
        private static bool IsConcreteAttribute(Type type)
        {
            return !type.IsAbstract && typeof(Attribute).IsAssignableFrom(type);
        }

        /// <summary>
        /// Where and how many times an attribute may be written.
        /// </summary>
        private static AttributeUsageAttribute UsageOf(Type type)
        {
            return type.GetCustomAttribute<AttributeUsageAttribute>(true) ?? new AttributeUsageAttribute(AttributeTargets.All);
        }

        /// <summary>
        /// Finds the property or the field a named argument sets, and works out its value.
        /// </summary>
        private KeyValuePair<MemberInfo, object> BindAttributeMember(TypeEntry type, AttributeNamedArgument node)
        {
            var member = FindAttributeMember(type.Materialize(), node.Name);
            if (member == null)
                Error(node.NameLocation, CompilerMessages.AttributeMemberNotFound, type, node.Name);

            var property = member as PropertyInfo;
            var field = member as FieldInfo;

            if (!IsWritable(member))
                Error(node.NameLocation, CompilerMessages.AttributeMemberReadOnly, type, node.Name);

            var wrapper = new FieldWrapper
            {
                Name = node.Name,
                DeclaringType = type,
                ObsoleteSource = () => ObsoleteInfo.Of(member)
            };

            if (!IsMemberAllowed(wrapper))
                Error(node.NameLocation, CompilerMessages.SafeModeIllegalMember, node.Name, type);

            CheckObsolete(node.NameLocation, wrapper);

            var value = EvaluateAttributeArgument(node.Value, out var valueType);
            var memberType = property != null ? property.PropertyType : field.FieldType;

            // an integer constant may be stored in any integer type it fits into: there is no
            // literal for most of them, and so no other way to set such a property
            var isCompatible = IsAttributeValueType(memberType)
                               && (TypeEntryCache.Of(memberType).IsExtendablyAssignableFrom(Resolver, valueType)
                                   || IsIntegerConstant(memberType) && value != null && IsIntegerConstant(value.GetType()));

            if (isCompatible)
            {
                try
                {
                    return new KeyValuePair<MemberInfo, object>(member, ConvertAttributeValue(value, memberType));
                }
                catch (Exception ex) when (ex is InvalidCastException || ex is OverflowException)
                {
                    // reported below, along with the types that never had a chance
                }
            }

            Error(node.Value, CompilerMessages.AttributeMemberTypeMismatch, node.Name, TypeEntryCache.Of(memberType), valueType);
            return default(KeyValuePair<MemberInfo, object>);
        }

        /// <summary>
        /// Finds a public instance property or field, the most derived one if the name is reused.
        /// </summary>
        internal static MemberInfo FindAttributeMember(Type type, string name)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly;

            for (var curr = type; curr != null; curr = curr.BaseType)
            {
                var found = curr.GetProperties(flags).FirstOrDefault(x => x.Name == name && x.GetIndexParameters().Length == 0)
                            ?? (MemberInfo) curr.GetField(name, flags);

                if (found != null)
                    return found;
            }

            return null;
        }

        /// <summary>
        /// Every property and field of an attribute that a named argument is able to set.
        /// </summary>
        internal static IEnumerable<KeyValuePair<string, Type>> AttributeMembersOf(Type type)
        {
            const BindingFlags flags = BindingFlags.Public | BindingFlags.Instance;

            var names = type.GetProperties(flags).Select(x => x.Name)
                            .Concat(type.GetFields(flags).Select(x => x.Name))
                            .Distinct()
                            .OrderBy(x => x, StringComparer.Ordinal);

            foreach (var name in names)
            {
                var member = FindAttributeMember(type, name);
                if (member == null || !IsWritable(member))
                    continue;

                var memberType = (member as PropertyInfo)?.PropertyType ?? ((FieldInfo) member).FieldType;
                if (IsAttributeValueType(memberType))
                    yield return new KeyValuePair<string, Type>(name, memberType);
            }
        }

        /// <summary>
        /// Whether a property or a field may be assigned from outside.
        /// </summary>
        private static bool IsWritable(MemberInfo member)
        {
            return member is FieldInfo field
                ? !field.IsInitOnly && !field.IsLiteral
                : ((PropertyInfo) member).GetSetMethod() != null;
        }

        /// <summary>
        /// Whether metadata is able to store a value of this type.
        /// </summary>
        internal static bool IsAttributeValueType(Type type)
        {
            if (type.IsArray)
                return type.GetArrayRank() == 1 && !type.GetElementType().IsArray && IsAttributeValueType(type.GetElementType());

            return type.IsEnum
                   || type.IsPrimitive && type != typeof(IntPtr) && type != typeof(UIntPtr)
                   || type == typeof(string)
                   || type == typeof(object)
                   || type == typeof(Type);
        }

        /// <summary>
        /// Whether a type is one of the integer ones, not counting enumerations and characters.
        /// </summary>
        private static bool IsIntegerConstant(Type type)
        {
            var code = Type.GetTypeCode(type);
            return !type.IsEnum && code >= TypeCode.SByte && code <= TypeCode.UInt64;
        }

        /// <summary>
        /// Finds the attribute type a name stands for, and reports it if there is none.
        /// </summary>
        private TypeEntry ResolveAttributeType(TypeSignature name)
        {
            var type = FindAttributeType(name, out var unsuitable, out var failure);

            if (ReferenceEquals(type, null))
            {
                if (!ReferenceEquals(unsuitable, null))
                    Error(name, CompilerMessages.AttributeTypeInvalid, unsuitable);

                throw failure;
            }

            // recorded only now: a record that happens to share the name of the attribute is
            // not what the attribute refers to, and renaming it must leave the attribute alone
            if (TrackTypeReferences)
                RecordTypeReference(name, type);

            CheckObsolete(name, type);
            return type;
        }

        /// <summary>
        /// Looks for the attribute type a name stands for, leaving no trace of having looked. The
        /// 'Attribute' suffix may be left out.
        /// </summary>
        /// <param name="name">The name as it is written.</param>
        /// <param name="unsuitable">A type of that name which is not an attribute, if there is one.</param>
        /// <param name="failure">Why the name could not be resolved, if it could not.</param>
        internal TypeEntry FindAttributeType(TypeSignature name, out TypeEntry unsuitable, out LensCompilerException failure)
        {
            var fullName = new TypeSignature(name.Name + "Attribute")
            {
                StartLocation = name.StartLocation,
                EndLocation = name.EndLocation
            };

            failure = null;
            unsuitable = null;

            foreach (var curr in new[] {name, fullName})
            {
                try
                {
                    var type = ResolveTypeCore(curr, false);
                    if (!type.IsDeclared && IsConcreteAttribute(type.Materialize()))
                        return type;

                    unsuitable = unsuitable ?? type;
                }
                catch (LensCompilerException ex)
                {
                    failure = failure ?? ex;
                }
            }

            return null;
        }

        /// <summary>
        /// Works out the value of an attribute argument, which has to be known at compile time.
        /// </summary>
        private object EvaluateAttributeArgument(NodeBase node, out TypeEntry type)
        {
            if (node is NullNode)
            {
                type = TypeEntryCache.Of<NullType>();
                return null;
            }

            if (node is TypeofOperatorNode typeofNode)
            {
                var value = ResolveType(typeofNode.TypeSignature);
                if (!IsTypeAllowed(value))
                    Error(node, CompilerMessages.SafeModeIllegalType, value.FullName);

                // metadata stores a type as its name, and nothing can look up a type of the script
                if (!value.ContainsDeclared)
                {
                    type = TypeEntryCache.Of<Type>();
                    return value.Materialize();
                }
            }

            if (node is GetMemberNode member && member.StaticType != null)
                return EvaluateConstantField(member, out type);

            if (node.IsConstant)
            {
                // checks the operand types of a constant expression before it is calculated
                node.Resolve(this);

                object value = node.ConstantValue;

                // metadata has no representation for a decimal
                if (value != null && !(value is decimal))
                {
                    type = TypeEntryCache.Of(value.GetType());
                    return value;
                }
            }

            Error(node, CompilerMessages.AttributeArgumentNotConstant);
            type = null;
            return null;
        }

        /// <summary>
        /// Reads the value of an enumeration member or a constant field.
        /// </summary>
        private object EvaluateConstantField(GetMemberNode node, out TypeEntry type)
        {
            var container = ResolveType(node.StaticType);
            if (!IsTypeAllowed(container))
                Error(node, CompilerMessages.SafeModeIllegalType, container.FullName);

            FieldWrapper field = null;
            try
            {
                field = ResolveField(container, node.MemberName);
            }
            catch (KeyNotFoundException)
            {
                Error(node, CompilerMessages.TypeIdentifierNotFound, container, node.MemberName);
            }

            if (!field.IsLiteral)
                Error(node, CompilerMessages.AttributeArgumentNotConstant);

            if (!IsMemberAllowed(field))
                Error(node, CompilerMessages.SafeModeIllegalMember, field.Name, field.DeclaringType);

            CheckObsolete(node, field);

            var value = field.FieldInfo.GetRawConstantValue();
            type = value == null ? TypeEntryCache.Of<NullType>() : field.FieldType;

            return field.FieldType.IsEnum ? Enum.ToObject(field.FieldType.Materialize(), value) : value;
        }

        /// <summary>
        /// Lays the values out the way the constructor declares its parameters: converted to their
        /// types, with the defaults filled in and the trailing ones packed into the param array.
        /// </summary>
        private static object[] MakeAttributeArguments(ConstructorWrapper ctor, object[] values)
        {
            var types = ctor.ArgumentTypes.Select(x => x.Materialize()).ToArray();
            var result = new object[types.Length];
            var simpleCount = ctor.IsVariadic ? types.Length - 1 : types.Length;

            for (var idx = 0; idx < simpleCount; idx++)
            {
                result[idx] = ConvertAttributeValue(
                    idx < values.Length ? values[idx] : ctor.OmittedArguments[idx - values.Length].Value,
                    types[idx]
                );
            }

            if (ctor.IsVariadic)
            {
                var itemType = types[simpleCount].GetElementType();
                var items = Array.CreateInstance(itemType, Math.Max(values.Length - simpleCount, 0));
                for (var idx = 0; idx < items.Length; idx++)
                    items.SetValue(ConvertAttributeValue(values[simpleCount + idx], itemType), idx);

                result[simpleCount] = items;
            }

            return result;
        }

        /// <summary>
        /// Converts a value to the exact type of the parameter, which is what metadata demands.
        /// </summary>
        private static object ConvertAttributeValue(object value, Type type)
        {
            if (value == null)
                return type.IsValueType ? Activator.CreateInstance(type) : null;

            return type.IsInstanceOfType(value)
                ? value
                : Convert.ChangeType(value, type, CultureInfo.InvariantCulture);
        }

        #endregion
    }
}

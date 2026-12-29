using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Lens.Resolver;

namespace Lens.Compiler.Entities
{
    /// <summary>
    /// An attribute bound to the constructor it calls and the values it passes.
    /// </summary>
    internal class AttributeEntity
    {
        #region Constructor

        public AttributeEntity(TypeEntry type, ConstructorInfo constructor, object[] arguments, IReadOnlyList<KeyValuePair<MemberInfo, object>> members)
        {
            Type = type;
            Constructor = constructor;
            Arguments = arguments;
            Members = members;
        }

        #endregion

        #region Fields

        /// <summary>
        /// The type of the attribute, which is always a host type.
        /// </summary>
        public readonly TypeEntry Type;

        /// <summary>
        /// The constructor the attribute is created with.
        /// </summary>
        public readonly ConstructorInfo Constructor;

        /// <summary>
        /// One value for every parameter of the constructor, already of the parameter's type.
        /// </summary>
        public readonly object[] Arguments;

        /// <summary>
        /// The properties and fields set by name, with values already of their types.
        /// </summary>
        public readonly IReadOnlyList<KeyValuePair<MemberInfo, object>> Members;

        #endregion

        #region Methods

        /// <summary>
        /// Creates the builder that writes the attribute into the assembly.
        /// </summary>
        public CustomAttributeBuilder CreateBuilder()
        {
            var properties = Members.Where(x => x.Key is PropertyInfo).ToArray();
            var fields = Members.Where(x => x.Key is FieldInfo).ToArray();

            return new CustomAttributeBuilder(
                Constructor,
                Arguments,
                properties.Select(x => (PropertyInfo) x.Key).ToArray(),
                properties.Select(x => x.Value).ToArray(),
                fields.Select(x => (FieldInfo) x.Key).ToArray(),
                fields.Select(x => x.Value).ToArray()
            );
        }

        #endregion
    }
}

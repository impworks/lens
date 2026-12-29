using System.Collections.Generic;
using System.Linq;
using Lens.Compiler;

namespace Lens.SyntaxTree.Declarations
{
    /// <summary>
    /// An attribute as written above a declaration:
    ///
    ///     @Obsolete "use bar instead" true
    ///     fun foo:int -> 1
    ///
    /// This entity is for the parser only - it becomes an AttributeEntity during compilation.
    /// </summary>
    internal class AttributeNode : LocationEntity
    {
        #region Constructor

        public AttributeNode()
        {
            Arguments = new List<NodeBase>();
            NamedArguments = new List<AttributeNamedArgument>();
        }

        #endregion

        #region Fields

        /// <summary>
        /// The name of the attribute, with or without the 'Attribute' suffix.
        /// </summary>
        public TypeSignature Name { get; set; }

        /// <summary>
        /// The arguments of the attribute's constructor.
        /// </summary>
        public List<NodeBase> Arguments { get; set; }

        /// <summary>
        /// The properties and fields of the attribute to be set after it is constructed.
        /// </summary>
        public List<AttributeNamedArgument> NamedArguments { get; set; }

        #endregion

        #region Debug

        protected bool Equals(AttributeNode other)
        {
            return Equals(Name, other.Name)
                   && Arguments.SequenceEqual(other.Arguments)
                   && NamedArguments.SequenceEqual(other.NamedArguments);
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((AttributeNode) obj);
        }

        public override int GetHashCode()
        {
            return Name != null ? Name.GetHashCode() : 0;
        }

        public override string ToString()
        {
            return "@" + Name;
        }

        #endregion
    }

    /// <summary>
    /// A value for a property or a field of an attribute: 'Order = 1'.
    /// </summary>
    internal class AttributeNamedArgument : LocationEntity
    {
        #region Fields

        /// <summary>
        /// The name of the property or the field.
        /// </summary>
        public string Name { get; set; }

        /// <summary>
        /// Where the name is written.
        /// </summary>
        public LocationEntity NameLocation { get; set; }

        /// <summary>
        /// The value to set.
        /// </summary>
        public NodeBase Value { get; set; }

        #endregion

        #region Debug

        protected bool Equals(AttributeNamedArgument other)
        {
            return string.Equals(Name, other.Name) && Equals(Value, other.Value);
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((AttributeNamedArgument) obj);
        }

        public override int GetHashCode()
        {
            return Name != null ? Name.GetHashCode() : 0;
        }

        #endregion
    }

    /// <summary>
    /// A declaration that attributes can be written above.
    /// </summary>
    internal interface IAttributeTarget
    {
        /// <summary>
        /// The attributes of the declaration, in the order they are written.
        /// </summary>
        List<AttributeNode> Attributes { get; set; }
    }
}

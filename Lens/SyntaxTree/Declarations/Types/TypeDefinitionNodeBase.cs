using System.Collections.Generic;
using System.Linq;

namespace Lens.SyntaxTree.Declarations.Types
{
    /// <summary>
    /// A base node for algebraic types and records.
    /// </summary>
    internal abstract class TypeDefinitionNodeBase<T> : NodeBase, IAttributeTarget
        where T : LocationEntity
    {
        #region Constructor

        protected TypeDefinitionNodeBase()
        {
            Entries = new List<T>();
            Attributes = new List<AttributeNode>();
        }

        #endregion

        #region Fields

        /// <summary>
        /// The name of the type.
        /// </summary>
        public string Name { get; set; }

        /// <summary>
        /// Where the name itself is written, as opposed to the whole declaration.
        ///
        /// Renaming needs this: StartLocation points at the 'record' keyword, and replacing that
        /// span would delete it.
        /// </summary>
        public LocationEntity NameLocation { get; set; }

        /// <summary>
        /// The entries of the type node.
        /// </summary>
        public List<T> Entries { get; }

        /// <summary>
        /// The generic parameters of the type, if any.
        /// </summary>
        public List<TypeParameterDefinition> TypeParameters { get; set; }

        /// <summary>
        /// The attributes written above the type.
        /// </summary>
        public List<AttributeNode> Attributes { get; set; }

        #endregion

        #region Debug

        protected bool Equals(TypeDefinitionNodeBase<T> other)
        {
            return string.Equals(Name, other.Name) && Entries.SequenceEqual(other.Entries) && Attributes.SequenceEqual(other.Attributes);
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((TypeDefinitionNodeBase<T>) obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return ((Name != null ? Name.GetHashCode() : 0) * 397) ^ (Entries != null ? Entries.GetHashCode() : 0);
            }
        }

        #endregion
    }
}
using System.Collections.Generic;
using System.Linq;
using Lens.Compiler;
using Lens.SyntaxTree.ControlFlow;

namespace Lens.SyntaxTree.Declarations.Functions
{
    /// <summary>
    /// A function that has a name.
    /// 
    /// This node is for parser only - it gets translated to a MethodEntity during compilation stage.
    /// </summary>
    internal class FunctionNode : FunctionNodeBase, IAttributeTarget
    {
        #region Constructor

        public FunctionNode()
        {
            Body = new CodeBlockNode(ScopeKind.FunctionRoot);
            Attributes = new List<AttributeNode>();
        }

        #endregion

        #region Fields

        /// <summary>
        /// Function name.
        /// </summary>
        public string Name { get; set; }

        /// <summary>
        /// Where the name itself is written, as opposed to the whole declaration.
        /// Renaming needs this: StartLocation points at the 'fun' keyword.
        /// </summary>
        public LocationEntity NameLocation { get; set; }

        /// <summary>
        /// Signature of function return type.
        /// </summary>
        public TypeSignature ReturnTypeSignature { get; set; }

        /// <summary>
        /// Checks whether the function can be memoized.
        /// </summary>
        public bool IsPure { get; set; }

        /// <summary>
        /// The generic parameters of the function, if any.
        /// </summary>
        public List<TypeParameterDefinition> TypeParameters { get; set; }

        /// <summary>
        /// The attributes written above the function.
        /// </summary>
        public List<AttributeNode> Attributes { get; set; }

        #endregion

        #region Debug

        protected bool Equals(FunctionNode other)
        {
            return base.Equals(other)
                   && string.Equals(Name, other.Name)
                   && IsPure.Equals(other.IsPure)
                   && Equals(ReturnTypeSignature, other.ReturnTypeSignature)
                   && Attributes.SequenceEqual(other.Attributes);
        }

        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((FunctionNode) obj);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                int hashCode = base.GetHashCode();
                hashCode = (hashCode * 397) ^ (Name != null ? Name.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ IsPure.GetHashCode();
                hashCode = (hashCode * 397) ^ (ReturnTypeSignature != null ? ReturnTypeSignature.GetHashCode() : 0);
                return hashCode;
            }
        }

        #endregion
    }
}
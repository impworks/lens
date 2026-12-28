using Lens.Compiler;
using Lens.Resolver;

namespace Lens.SyntaxTree
{
    /// <summary>
    /// Marks a node that can either return an object or it's address in memory.
    /// </summary>
    internal interface IPointerProvider
    {
        /// <summary>
        /// Indicates that the argument is passed by reference.
        /// This one comes from the source ('ref x'), unlike the request for a pointer, which is a
        /// binding result and lives in Context.IsPointerRequired.
        /// </summary>
        bool RefArgumentRequired { get; set; }
    }

    /// <summary>
    /// Marks a node that is only inserted into the script by the compiler itself.
    /// When resolving a block's expression type, meta nodes are ignored.
    /// </summary>
    internal interface IMetaNode
    {
    }

    /// <summary>
    /// Marks a literal made of other expressions, whose items can take their types from the type
    /// the literal as a whole is expected to have.
    /// </summary>
    internal interface IContainerLiteral
    {
        /// <summary>
        /// Tells the items which types the expected type of the literal implies for them.
        /// A type the literal cannot produce says nothing, and is left for the caller to report.
        /// </summary>
        void ApplyTargetType(Context ctx, TypeEntry targetType);
    }
}
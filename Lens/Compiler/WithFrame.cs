using System.Collections.Generic;
using Lens.Resolver;
using Lens.SyntaxTree;
using Lens.SyntaxTree.Expressions.GetSet;

namespace Lens.Compiler
{
    /// <summary>
    /// What a 'with' expression adds to the scope of its block: the members of a value, or the
    /// static members of a type, reachable by their bare names.
    ///
    /// The frame belongs to the scope of the block, so it sits in the scope chain exactly where
    /// the block does: a name declared inside the block is found before the frame is asked, and
    /// everything declared further out is found only when the frame does not have the name.
    /// </summary>
    internal class WithFrame
    {
        #region Constructor

        public WithFrame(TypeEntry type, Local target)
        {
            Type = type;
            Target = target;
        }

        #endregion

        #region Fields

        /// <summary>
        /// The type whose members the block can name.
        /// </summary>
        public readonly TypeEntry Type;

        /// <summary>
        /// The variable that holds the value the members are read from.
        /// Null when the argument was a type: its static members need no receiver.
        /// </summary>
        public readonly Local Target;

        /// <summary>
        /// Whether the frame offers the static members of a type rather than the instance members
        /// of a value.
        /// </summary>
        public bool IsStatic => Target == null;

        #endregion

        #region Methods

        /// <summary>
        /// Builds the member read that a bare name inside the block stands for.
        /// </summary>
        public GetMemberNode CreateGetter(LocationEntity origin, string name, List<TypeSignature> hints = null)
        {
            var node = new GetMemberNode {MemberName = name};

            if (hints != null)
                node.TypeHints = hints;

            return Bind(node, origin);
        }

        /// <summary>
        /// Builds the member assignment that an assignment to a bare name inside the block stands for.
        /// </summary>
        public SetMemberNode CreateSetter(LocationEntity origin, string name, NodeBase value)
        {
            return Bind(new SetMemberNode {MemberName = name, Value = value}, origin);
        }

        /// <summary>
        /// Points a member access at the frame, and gives it the location of the name it replaces
        /// so that whatever is wrong with it is reported where the name is written.
        /// </summary>
        private T Bind<T>(T node, LocationEntity origin)
            where T : MemberNodeBase
        {
            if (IsStatic)
                node.StaticTypeInfo = Type;
            else
                node.Expression = Expr.Get(Target);

            if (origin != null)
            {
                node.StartLocation = origin.StartLocation;
                node.EndLocation = origin.EndLocation;
            }

            return node;
        }

        #endregion
    }

    /// <summary>
    /// A place in the source where a bare name was bound to a member through a 'with' frame.
    /// </summary>
    internal class WithReference
    {
        public WithReference(LocationEntity location, WithFrame frame, string name)
        {
            Location = location;
            Frame = frame;
            Name = name;
        }

        /// <summary>
        /// The node that names the member. It may span more than the name - an assignment covers
        /// its value as well - and always starts with it.
        /// </summary>
        public readonly LocationEntity Location;

        public readonly WithFrame Frame;

        public readonly string Name;
    }
}

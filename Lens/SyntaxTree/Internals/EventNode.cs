using System.Collections.Generic;
using Lens.Compiler;
using Lens.Resolver;
using Lens.SyntaxTree.Expressions.GetSet;
using Lens.Utils;

namespace Lens.SyntaxTree.Internals
{
    /// <summary>
    /// A node that represents subscription/unsubscription of an event.
    /// </summary>
    internal class EventNode : NodeBase
    {
        #region Constructor

        public EventNode(EventWrapper evt, SetMemberNode node, bool isSubscription)
        {
            _event = evt;
            _isSubscription = isSubscription;
            _node = node;
            _callback = Expr.CastTransparent(node.Value, _event.EventHandlerType.Materialize());
        }

        #endregion

        #region Fields

        /// <summary>
        /// Node containing the event expression and name.
        /// </summary>
        private readonly SetMemberNode _node;

        /// <summary>
        /// Callback expression to bind to event.
        /// </summary>
        private NodeBase _callback;

        /// <summary>
        /// Flag indicating that the 
        /// </summary>
        private readonly bool _isSubscription;

        /// <summary>
        /// The event entity.
        /// </summary>
        private readonly EventWrapper _event;

        #endregion

        #region Transform

        internal override IEnumerable<NodeChild> GetChildren()
        {
            // the object the event belongs to names a variable like any other expression does,
            // and a lambda that subscribes to it has to capture that variable
            if (_node.Expression != null)
                yield return new NodeChild(_node.Expression, true);

            yield return new NodeChild(_callback);
        }

        #endregion

        #region Emit

        protected override void EmitInternal(Context ctx, bool mustReturn)
        {
            var gen = ctx.CurrentMethod.Generator;

            _node.Expression?.EmitNodeForAccess(ctx, _event.ConstrainedTo != null);

            _callback.Emit(ctx, true);

            var method = _isSubscription ? _event.AddMethod : _event.RemoveMethod;
            gen.EmitCall(method, true, _event.ConstrainedTo?.Materialize());
        }

        #endregion
    }
}
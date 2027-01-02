using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Lens.Resolver;
using Lens.SyntaxTree;

namespace Lens.Compiler
{
    /// <summary>
    /// Name lookup through the 'with' expressions that enclose the code being bound.
    /// </summary>
    internal partial class Context
    {
        #region Fields

        /// <summary>
        /// Every bare name that was bound to a member through a 'with' frame.
        ///
        /// Compilation has no use for the list. An editor does: such a name looks exactly like a
        /// variable or a function, and only binding knows that it is neither.
        /// </summary>
        private readonly List<WithReference> _withReferences = new List<WithReference>();

        /// <summary>
        /// Every bare name that was bound to a member through a 'with' frame.
        /// </summary>
        internal IReadOnlyList<WithReference> WithReferences => _withReferences;

        #endregion

        #region Methods

        /// <summary>
        /// Finds the 'with' frame that a bare name belongs to, if any.
        ///
        /// The scopes are asked from the innermost one outwards. A scope answers with its own
        /// locals first, so a name declared inside a 'with' block shadows a member, and a member
        /// shadows everything declared outside the block - variables, functions and globals alike.
        /// </summary>
        public WithFrame FindWithFrame(string name)
        {
            if (string.IsNullOrEmpty(name))
                return null;

            for (var scope = Scope; scope != null; scope = scope.OuterScope)
            {
                if (scope.Locals.ContainsKey(name))
                    return null;

                var frame = scope.With;
                if (frame != null && HasWithMember(frame.Type, name, frame.IsStatic))
                    return frame;
            }

            return null;
        }

        /// <summary>
        /// Records that a name in the source was bound through a 'with' frame.
        /// </summary>
        public void RecordWithReference(LocationEntity location, WithFrame frame, string name)
        {
            // only the source names a member: the nodes the compiler synthesises while expanding
            // carry no location and are not somewhere anyone can navigate to
            if (location == null || location.StartLocation.Line == 0)
                return;

            foreach (var curr in _withReferences)
            {
                if (ReferenceEquals(curr.Location, location))
                    return;
            }

            _withReferences.Add(new WithReference(location, frame, name));
        }

        /// <summary>
        /// Checks whether a type has a field, a property, an event or a method of a given name
        /// that a 'with' block can reach: an instance one for a value, a static one for a type.
        /// Extension methods are not members and are never found here.
        /// </summary>
        public bool HasWithMember(TypeEntry type, string name, bool isStatic)
        {
            if (ReferenceEquals(type, null))
                return false;

            // the length of an array is not a property reflection reports
            if (!isStatic && type.IsVectorArray && name == "Length")
                return true;

            return ProbeWithMember(() => ResolveField(type, name), isStatic)
                   || ProbeWithMember(() => ResolveProperty(type, name), isStatic)
                   || ProbeWithMember(() => ResolveEvent(type, name), isStatic)
                   || HasMethodNamed(type, name, isStatic);
        }

        /// <summary>
        /// Checks whether the member a 'with' frame offers under a name is a method, rather than
        /// something that holds a value.
        /// </summary>
        internal bool IsWithMethod(WithFrame frame, string name)
        {
            var type = frame.Type;
            var isStatic = frame.IsStatic;

            if (!isStatic && type.IsVectorArray && name == "Length")
                return false;

            return !ProbeWithMember(() => ResolveField(type, name), isStatic)
                   && !ProbeWithMember(() => ResolveProperty(type, name), isStatic)
                   && !ProbeWithMember(() => ResolveEvent(type, name), isStatic);
        }

        /// <summary>
        /// Asks one of the member lookups whether it knows a name, and whether what it found is
        /// reached the way the frame reaches its members.
        /// </summary>
        private static bool ProbeWithMember(Func<WrapperBase> lookup, bool isStatic)
        {
            try
            {
                var found = lookup();
                return found != null && found.IsStatic == isStatic;
            }
            catch (KeyNotFoundException)
            {
                return false;
            }
            catch (NotSupportedException)
            {
                // a type that is still being built cannot be reflected over
                return false;
            }
            catch (AmbiguousMatchException)
            {
                // the name is there, more than once: which one is meant is for the access to say
                return true;
            }
        }

        #endregion
    }
}

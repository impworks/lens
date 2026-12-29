using System;
using Lens.Compiler.Entities;
using Lens.Resolver;
using Lens.SyntaxTree;
using Lens.Translations;

namespace Lens.Compiler
{
    /// <summary>
    /// Reporting the use of everything marked with [Obsolete].
    ///
    /// The diagnostics are recorded rather than thrown: what an obsolete entity is and what type it
    /// has is known perfectly well, so binding carries on and finds whatever else there is to find.
    /// </summary>
    internal partial class Context
    {
        #region Fields

        /// <summary>
        /// How many of the declarations currently being resolved are obsolete themselves.
        /// </summary>
        private int _obsoleteDeclarationDepth;

        /// <summary>
        /// How many of the errors found so far leave everything else in the script as clear as it
        /// was: the use of something obsolete, or an attribute that does not bind.
        /// </summary>
        private int _harmlessErrorCount;

        #endregion

        #region Properties

        /// <summary>
        /// How many of the errors found so far have left something unbound. An editor stops at
        /// these, because going on would only produce noise, but not at the harmless ones: half an
        /// attribute being typed must not take the rest of the file with it.
        /// </summary>
        private int BlockingErrorCount => Diagnostics.ErrorCount - _harmlessErrorCount;

        /// <summary>
        /// The innermost node being bound that was written in the source.
        ///
        /// A node synthesized by an expansion has no location, and a problem found in one belongs
        /// to the source it was expanded from. Null while binding a body no one wrote, such as
        /// the generated equality members of a record: nothing in there is a use by the script.
        /// </summary>
        internal LocationEntity CurrentSource { get; set; }

        /// <summary>
        /// Whether the code being bound belongs to a declaration that is obsolete itself.
        ///
        /// Obsolete code may refer to obsolete code: a recursive function could not be marked as
        /// obsolete otherwise.
        /// </summary>
        private bool IsInObsoleteDeclaration => _obsoleteDeclarationDepth > 0
                                                || CurrentMethod?.Obsolete != null
                                                || CurrentType?.Obsolete != null;

        #endregion

        #region Methods

        /// <summary>
        /// Makes a node the current source if it has a location, and returns the previous source,
        /// which the caller must restore.
        /// </summary>
        internal LocationEntity EnterSource(LocationEntity entity)
        {
            var previous = CurrentSource;

            if (HasLocation(entity))
                CurrentSource = entity;

            return previous;
        }

        /// <summary>
        /// Resolves a part of a declaration, given what the declaration's own attribute says.
        /// </summary>
        internal void WithinDeclaration(ObsoleteInfo obsolete, Action act)
        {
            WithinDeclaration(obsolete != null, act);
        }

        /// <summary>
        /// Resolves a part of a declaration, given whether it may refer to obsolete entities.
        /// </summary>
        private void WithinDeclaration(bool isObsolete, Action act)
        {
            var increment = isObsolete ? 1 : 0;
            _obsoleteDeclarationDepth += increment;

            try
            {
                act();
            }
            finally
            {
                _obsoleteDeclarationDepth -= increment;
            }
        }

        /// <summary>
        /// Reports a use of a member if it is obsolete.
        /// </summary>
        internal void CheckObsolete(LocationEntity where, WrapperBase member)
        {
            var obsolete = member?.Obsolete;
            if (obsolete == null)
                return;

            var type = member.DeclaringType;
            var name = member.Name == null
                ? type.ToString()
                : type == MainType.TypeInfo
                    ? member.Name
                    : type + "." + member.Name;

            ReportObsolete(where, obsolete, name);
        }

        /// <summary>
        /// Reports a use of a function referred to by name if it is obsolete.
        /// </summary>
        internal void CheckObsolete(LocationEntity where, MethodEntity method)
        {
            ReportObsolete(where, method?.Obsolete, method?.Name);
        }

        /// <summary>
        /// Reports a use of a type if it is obsolete, saying nothing about its type arguments.
        /// </summary>
        internal void CheckObsolete(LocationEntity where, TypeEntry type)
        {
            if (ReferenceEquals(type, null) || type.IsGenericParameter)
                return;

            var definition = type.GetGenericDefinition();
            if (ReferenceEquals(definition, null))
                definition = type;

            var obsolete = definition is TypeEntityEntry declared
                ? declared.Entity.Obsolete
                : definition.ContainsDeclared
                    ? null
                    : ObsoleteInfo.Of(definition.Materialize());

            ReportObsolete(where, obsolete, type.ToString());
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Reports every obsolete type a signature names, each at the place that names it.
        /// </summary>
        /// <param name="signature">The signature, or a part of one.</param>
        /// <param name="type">The type the signature stands for.</param>
        /// <param name="outer">The closest enclosing signature that has a location.</param>
        private void CheckObsoleteSignature(TypeSignature signature, TypeEntry type, LocationEntity outer = null)
        {
            var where = HasLocation(signature) ? signature : outer;

            // a signature the compiler built for itself is not a use of the type by the script
            if (where == null || ReferenceEquals(type, null))
                return;

            var isElement = signature.Postfix != null && signature.Postfix.StartsWith("[");
            if (isElement)
            {
                CheckObsoleteSignature(signature.Arguments[0], type.ElementType, where);
                return;
            }

            // T? and T~ are shorthands for a generic type nobody needs to be warned about
            if (string.IsNullOrEmpty(signature.Postfix))
                CheckObsolete(where, type);

            if (signature.Arguments == null)
                return;

            var arguments = type.GenericArguments;
            for (var idx = 0; idx < signature.Arguments.Length && idx < arguments.Length; idx++)
                CheckObsoleteSignature(signature.Arguments[idx], arguments[idx], where);
        }

        /// <summary>
        /// Records the diagnostic an obsolete entity calls for.
        /// </summary>
        private void ReportObsolete(LocationEntity where, ObsoleteInfo obsolete, string name)
        {
            if (obsolete == null || IsInObsoleteDeclaration)
                return;

            var location = HasLocation(where) ? where : CurrentSource;
            if (location == null)
                return;

            var errorsBefore = Diagnostics.ErrorCount;

            Diagnostics.Add(
                obsolete.IsError ? DiagnosticSeverity.Error : DiagnosticSeverity.Warning,
                location,
                string.IsNullOrEmpty(obsolete.Message)
                    ? string.Format(CompilerMessages.ObsoleteEntity, name)
                    : string.Format(CompilerMessages.ObsoleteEntityMessage, name, obsolete.Message)
            );

            // compared rather than assumed: the same problem found twice is recorded once
            _harmlessErrorCount += Diagnostics.ErrorCount - errorsBefore;
        }

        /// <summary>
        /// Whether an entity was written in the source, as opposed to being made up by the compiler.
        /// </summary>
        private static bool HasLocation(LocationEntity entity)
        {
            return entity != null && (entity.StartLocation.Line != 0 || entity.StartLocation.Offset != 0);
        }

        #endregion
    }
}

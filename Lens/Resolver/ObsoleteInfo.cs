using System;
using System.Reflection;

namespace Lens.Resolver
{
    /// <summary>
    /// What an [Obsolete] attribute says about the type or the member it is applied to.
    /// </summary>
    internal sealed class ObsoleteInfo
    {
        #region Constructor

        public ObsoleteInfo(ObsoleteAttribute attribute)
        {
            Message = attribute.Message;
            IsError = attribute.IsError;
        }

        #endregion

        #region Fields

        /// <summary>
        /// The explanation given by the author of the attribute, if any.
        /// </summary>
        public readonly string Message;

        /// <summary>
        /// Whether using the entity is an error rather than a warning.
        /// </summary>
        public readonly bool IsError;

        /// <summary>
        /// The markers the C# compiler puts on perfectly current entities to keep compilers older
        /// than a language feature away from them: every ref struct, and every constructor of a type
        /// with required members. Their author has not declared anything obsolete.
        /// </summary>
        private static readonly string[] CompilerMarkers =
        {
            "Types with embedded references are not supported in this version of your compiler.",
            "Constructors of types with required members are not supported in this version of your compiler."
        };

        #endregion

        #region Methods

        /// <summary>
        /// Reads the attribute off a host type or member. Returns null if it is not obsolete.
        /// </summary>
        public static ObsoleteInfo Of(MemberInfo member)
        {
            var attribute = member == null
                ? null
                : (ObsoleteAttribute) Attribute.GetCustomAttribute(member, typeof(ObsoleteAttribute), false);

            return attribute == null || Array.IndexOf(CompilerMarkers, attribute.Message) >= 0
                ? null
                : new ObsoleteInfo(attribute);
        }

        /// <summary>
        /// Combines what an entity says about itself with what it inherits from its container. Its
        /// own words win, unless that would turn an error into a warning. Either may be null.
        /// </summary>
        public static ObsoleteInfo Stricter(ObsoleteInfo own, ObsoleteInfo inherited)
        {
            if (own == null || inherited == null)
                return own ?? inherited;

            return inherited.IsError && !own.IsError ? inherited : own;
        }

        #endregion
    }
}

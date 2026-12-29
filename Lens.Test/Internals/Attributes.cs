using System;

namespace Lens.Test.Internals
{
    public enum MarkKind
    {
        None,
        Good,

        [Obsolete("use Good", true)]
        Bad
    }

    [AttributeUsage(AttributeTargets.Method | AttributeTargets.Class | AttributeTargets.Field, AllowMultiple = true)]
    public class MarkAttribute : Attribute
    {
        public const string DefaultName = "default";
        public static readonly string NotConstant = "test";

        public MarkAttribute() { Text = "none"; }
        public MarkAttribute(string name) { Text = "name:" + (name ?? "null"); }
        public MarkAttribute(string name, long value, MarkKind kind = MarkKind.Good) { Text = name + ":" + value + ":" + kind; }
        public MarkAttribute(MarkKind kind) { Text = "kind:" + kind; }
        public MarkAttribute(Type type) { Text = "type:" + type.Name; }
        public MarkAttribute(bool flag, params int[] values) { Text = flag + ":" + string.Join(",", values); }

        public string Text { get; }

        public string Comment { get; set; }
        public long Order { get; set; }
        public byte Small { get; set; }
        public MarkKind Kind { get; set; }
        public Type Type { get; set; }
        public object Any { get; set; }
        public bool Flag;

        public decimal Unstorable { get; set; }
        public static string Static { get; set; }
        public string PrivateSetter { get; private set; }
        public readonly string ReadOnly = "";

        [Obsolete("no old", true)]
        public string Old { get; set; }
    }

    [AttributeUsage(AttributeTargets.Class)]
    public class ClassOnlyAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Method)]
    public class MethodOnlyAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Field)]
    public class FieldOnlyAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Assembly)]
    public class AssemblyOnlyAttribute : Attribute
    {
    }

    public abstract class AbstractMarkAttribute : Attribute
    {
    }

    public class ObsoleteMembers
    {
        [Obsolete("no ctor", true)]
        public ObsoleteMembers(int x) { }

        public ObsoleteMembers() { }

        [Obsolete("no {braces}", true)]
        public int Method() => 1;

        [Obsolete("careful")]
        public int Warned() => 2;

        [Obsolete]
        public int WarnedSilently => 3;

        [Obsolete("no property", true)]
        public int Property { get; set; }

        [Obsolete("no field", true)]
        public int Field;

        [Obsolete("no static", true)]
        public static int StaticMethod(int x) => x;

        [Obsolete("no event", true)]
        public event Action Event { add { } remove { } }

        [Obsolete("no indexer", true)]
        public int this[int idx] { get => idx; set { } }

        // an overload that is current is not affected by the one that is not
        [Obsolete("no int", true)]
        public int Overloaded(int x) => x;
        public int Overloaded(string x) => 42;

        [Obsolete("no plus", true)]
        public static ObsoleteMembers operator +(ObsoleteMembers a, ObsoleteMembers b) => a;

        [Obsolete("no minus", true)]
        public static ObsoleteMembers operator -(ObsoleteMembers a) => a;
    }

    [Obsolete("no type", true)]
    public class ObsoleteType
    {
        public static int Value = 1;
    }

    [Obsolete("no generic", true)]
    public class ObsoleteGeneric<T>
    {
    }

#if NET_CORE
    /// <summary>
    /// The C# compiler marks the constructor of such a type with an [Obsolete] of its own.
    /// </summary>
    public class RequiredMembers
    {
        public required int X { get; set; }
    }
#endif

    public static class ObsoleteExtensions
    {
        [Obsolete("no extension", true)]
        public static int ObsoleteExtension(this string x) => 1;
    }
}

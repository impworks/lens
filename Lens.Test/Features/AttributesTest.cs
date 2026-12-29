using System;
using System.Linq;
using System.Reflection;
using Lens.Analysis;
using Lens.Compiler;
using Lens.Lexer;
using Lens.SyntaxTree;
using Lens.SyntaxTree.Declarations;
using Lens.SyntaxTree.Declarations.Functions;
using Lens.Test.Internals;
using Lens.Translations;
using NUnit.Framework;

namespace Lens.Test.Features
{
    [TestFixture]
    internal class AttributesTest : TestBase
    {
        private const string Use = "use Lens.Test.Internals\n";

        /// <summary>
        /// Compiles a script and returns the type that holds its functions.
        /// </summary>
        private static Type CompileType(string src)
        {
            return CreateCompiler(new LensCompilerOptions()).Compile(Use + src).Target.GetType();
        }

        private static string[] MarksOf(MemberInfo member)
        {
            return member.GetCustomAttributes(typeof(MarkAttribute), false).Cast<MarkAttribute>().Select(x => x.Text).OrderBy(x => x).ToArray();
        }

        [Test]
        public void Parsing()
        {
            var fun = (FunctionNode) Expr.Fun("test", new[] {Expr.Arg("x", "int")}, Expr.Get("x"));
            fun.Attributes.Add(Expr.Attribute("NotZero", Expr.Str("y"), Expr.Int(1)));
            fun.Attributes.Add(Expr.Attribute("My.CanBeZero"));

            TestParser("@NotZero \"y\" 1\n@My.CanBeZero\n\nfun test (x:int) -> x", fun);
        }

        [Test]
        public void ParsingEntries()
        {
            var name = Expr.Field("Name", "string");
            var attribute = Expr.Attribute("Mark", Expr.Str("a"));
            attribute.NamedArguments.Add(new AttributeNamedArgument {Name = "Order", Value = Expr.Int(1)});
            attribute.NamedArguments.Add(new AttributeNamedArgument {Name = "Flag", Value = Expr.True()});
            name.Attributes.Add(attribute);

            TestParser(
                "record Rec\n    Id : int\n    @Mark \"a\" Order=1 Flag = true\n    Name : string",
                Expr.Record("Rec", Expr.Field("Id", "int"), name)
            );

            var label = Expr.Label("Baz", "int");
            label.Attributes.Add(Expr.Attribute("A"));
            label.Attributes.Add(Expr.Attribute("B"));

            TestParser("type Foo\n    @A\n    @B\n    Baz of int\n    Bar", Expr.Type("Foo", label, Expr.Label("Bar")));
        }

        [Test]
        public void ParserErrors()
        {
            TestError("@Mark Order=1 2\nfun test:int -> 1", ParserMessages.AttributePositionalArgumentAfterNamed);
            TestError("@Mark Order=\nfun test:int -> 1", ParserMessages.AttributeArgumentValueExpected);
            TestError("record Rec\n    X : int\n    @Mark\n\n1", ParserMessages.AttributeTargetExpected);
            TestError("record Rec\n    @Mark X : int", ParserMessages.AttributeSeparatorExpected);
            TestError("type Foo\n    Bar\n    @Mark", ParserMessages.AttributeTargetExpected);
            TestError("@\nfun test -> 1", ParserMessages.AttributeNameExpected);
            TestError("@Mark fun test:int -> 1", ParserMessages.AttributeSeparatorExpected);
            TestError("@Mark\nlet x = 1", ParserMessages.AttributeTargetExpected);
            TestError("@Mark", ParserMessages.AttributeTargetExpected);
        }

        [TestCase("@Mark", "none")]
        [TestCase("@MarkAttribute", "none")]
        [TestCase("@Lens.Test.Internals.Mark", "none")]
        [TestCase("@Mark ()", "none")]
        [TestCase("@Mark \"a\"", "name:a")]
        [TestCase("@Mark MarkAttribute::DefaultName", "name:default")]
        [TestCase("@Mark \"a\" 1", "a:1:Good")]
        [TestCase("@Mark \"a\" (-1) MarkKind::None", "a:-1:None")]
        [TestCase("@Mark (\"a\" + \"b\")", "name:ab")]
        [TestCase("@Mark MarkKind::Good", "kind:Good")]
        [TestCase("@Mark (typeof int)", "type:Int32")]
        [TestCase("@Mark true", "True:")]
        [TestCase("@Mark true 1 2", "True:1,2")]
        public void FunctionAttribute(string attribute, string expected)
        {
            var type = CompileType(attribute + "\nfun test:int (x:int) -> x\ntest 1");
            Assert.AreEqual(new[] {expected}, MarksOf(type.GetMethod("test")));
        }

        [Test]
        public void SeveralAttributes()
        {
            var type = CompileType("@Mark \"a\"\n@Mark \"b\"\nfun test:int -> 1\ntest ()");
            Assert.AreEqual(new[] {"name:a", "name:b"}, MarksOf(type.GetMethod("test")));
        }

        [TestCase("@Mark\npure fun test:int (x:int) -> x")]
        [TestCase("@Mark\nfun test<T>:T (x:T) -> x")]
        [TestCase("@Mark\nfun test:int~ (x:int) ->\n    yield x")]
        [TestCase("@Mark\nfun test:Task<int> (x:int) ->\n    await (Task::Delay 1)\n    x")]
        public void FunctionKinds(string src)
        {
            Assert.AreEqual(new[] {"none"}, MarksOf(CompileType(src).GetMethod("test")));
        }

        [TestCase("@Mark\n@ClassOnly\nrecord Rec\n    X : int\n\nnew Rec 1")]
        [TestCase("@Mark\n@ClassOnly\nrecord Rec<T>\n    X : T\n\nnew Rec<int> 1")]
        public void RecordAttribute(string src)
        {
            var type = Compile(Use + src).GetType();
            Assert.AreEqual(new[] {"none"}, MarksOf(type));
            Assert.IsTrue(type.IsDefined(typeof(ClassOnlyAttribute), false));
        }

        [Test]
        public void TypeAttribute()
        {
            var type = Compile(Use + "@Mark\ntype Foo\n    Bar\n    Baz of int\n\nBaz 1").GetType();
            Assert.AreEqual(new[] {"none"}, MarksOf(type.BaseType));
        }

        [Test]
        public void FieldAttribute()
        {
            var type = Compile(Use + "record Rec<T>\n    @Mark \"a\"\n    @Mark \"b\" Order=2\n    X : T\n\n    Y : int\n\nnew Rec<int> 1 2").GetType();
            Assert.AreEqual(new[] {"name:a", "name:b"}, MarksOf(type.GetField("X")));
            Assert.IsEmpty(MarksOf(type.GetField("Y")));
        }

        [Test]
        public void LabelAttribute()
        {
            var type = Compile(Use + "@Mark \"type\"\ntype Foo\n    @Mark \"bar\"\n    Bar\n    @Mark \"baz\"\n    @ClassOnly\n    Baz of int\n\nBaz 1").GetType();
            Assert.AreEqual(new[] {"name:baz"}, MarksOf(type));
            Assert.AreEqual(new[] {"name:type"}, MarksOf(type.BaseType));
            Assert.AreEqual(new[] {"name:bar"}, MarksOf(type.Assembly.GetType("Bar")));
        }

        [TestCase("Comment=\"x\"", "Comment", "x")]
        [TestCase("Comment=(\"x\" + \"y\")", "Comment", "xy")]
        [TestCase("Comment=null", "Comment", null)]
        [TestCase("Order=1", "Order", 1L)]
        [TestCase("Order=(-1)", "Order", -1L)]
        [TestCase("Small=255", "Small", (byte) 255)]
        [TestCase("Kind=MarkKind::Good", "Kind", MarkKind.Good)]
        [TestCase("Type=(typeof int)", "Type", typeof(int))]
        [TestCase("Any=1", "Any", 1)]
        [TestCase("Any=MarkKind::Good", "Any", MarkKind.Good)]
        [TestCase("\"a\" 1 Comment=\"x\" Order=2", "Order", 2L)]
        public void NamedArgument(string arguments, string name, object expected)
        {
            var method = CompileType("@Mark " + arguments + "\nfun test:int -> 1\ntest ()").GetMethod("test");
            var mark = method.GetCustomAttributes(typeof(MarkAttribute), false).Single();
            Assert.AreEqual(expected, typeof(MarkAttribute).GetProperty(name).GetValue(mark));
        }

        [Test]
        public void NamedArgumentSetsField()
        {
            var method = CompileType("@Mark Flag=true\nfun test:int -> 1\ntest ()").GetMethod("test");
            Assert.IsTrue(((MarkAttribute) method.GetCustomAttributes(typeof(MarkAttribute), false).Single()).Flag);
        }

        [TestCase("Unknown=1", nameof(CompilerMessages.AttributeMemberNotFound))]
        [TestCase("Static=\"a\"", nameof(CompilerMessages.AttributeMemberNotFound))]
        [TestCase("Text=\"a\"", nameof(CompilerMessages.AttributeMemberReadOnly))]
        [TestCase("PrivateSetter=\"a\"", nameof(CompilerMessages.AttributeMemberReadOnly))]
        [TestCase("ReadOnly=\"a\"", nameof(CompilerMessages.AttributeMemberReadOnly))]
        [TestCase("Order=1 Order=2", nameof(CompilerMessages.AttributeMemberDuplicated))]
        [TestCase("Order=\"a\"", nameof(CompilerMessages.AttributeMemberTypeMismatch))]
        [TestCase("Order=null", nameof(CompilerMessages.AttributeMemberTypeMismatch))]
        [TestCase("Comment=1", nameof(CompilerMessages.AttributeMemberTypeMismatch))]
        [TestCase("Small=256", nameof(CompilerMessages.AttributeMemberTypeMismatch))]
        [TestCase("Kind=1", nameof(CompilerMessages.AttributeMemberTypeMismatch))]
        [TestCase("Unstorable=1", nameof(CompilerMessages.AttributeMemberTypeMismatch))]
        [TestCase("Order=foo", nameof(CompilerMessages.AttributeArgumentNotConstant))]
        [TestCase("Old=\"a\"", nameof(CompilerMessages.ObsoleteEntityMessage))]
        public void NamedArgumentErrors(string arguments, string message)
        {
            var expected = (string) typeof(CompilerMessages).GetProperty(message).GetValue(null);
            TestError(Use + "@Mark " + arguments + "\nfun test:int -> 1", expected);
        }

        [Test]
        public void EntryBindingErrors()
        {
            TestError(Use + "record Rec\n    @ClassOnly\n    X : int", CompilerMessages.AttributeTargetMismatch);
            TestErrorAt("type Foo\n    Bar\n    @Unknown\n    Baz", CompilerMessages.TypeNotFound, 3, 6, 3, 13);
        }

        [Test]
        public void EditorSeesEntriesUnderAttributes()
        {
            const string src = "record Rec\n    @Obsolete \"old\"\n    X : int\n\n@Mark Order=1\nfun Order:int -> 1\nOrder ()";
            using (var analysis = new ScriptAnalyzer().Analyze(src))
            {
                var orders = analysis.Tokens.Where(x => x.Text == "Order").Select(x => x.Kind).ToArray();
                Assert.AreEqual(new[] {TokenKind.Field, TokenKind.Function, TokenKind.Function}, orders);
                Assert.AreEqual(TokenKind.Field, analysis.Tokens.Single(x => x.Text == "X").Kind);

                // renaming the function leaves the property of the attribute alone
                Assert.AreEqual(2, analysis.FindSymbol(new LexemLocation {Line = 6, Offset = 5}).References.Count);
                Assert.IsNull(analysis.FindSymbol(new LexemLocation {Line = 5, Offset = 7}), "The attribute is not in scope!");
            }
        }

        [TestCase("@Unknown\nfun f:int -> 1\nunknownName", 2)]
        [TestCase("use Lens.Test.Internals\nfun f:int (x:ObsoleteType) -> 1\nunknownName", 2)]
        [TestCase("use Lens.Test.Internals\nlet o = new ObsoleteMembers ()\no.Method ()\npure fun f:int -> unknownName", 2)]
        public void EditorCarriesOnAfterHarmlessErrors(string src, int count)
        {
            var analyzer = new ScriptAnalyzer();
            analyzer.AddReference(typeof(MarkAttribute).Assembly);
            using (var analysis = analyzer.Analyze(src))
                Assert.AreEqual(count, analysis.Diagnostics.Count(x => x.IsError), string.Join(" | ", analysis.Diagnostics.Select(x => x.Message)));
        }

#if NET_CORE
        [Test]
        public void SerializerReadsAttributes()
        {
            const string src = @"
use System.Runtime.Serialization

@DataContract
record User
    @DataMember Name=""user_name"" Order=1
    Name : string
    Age : int

new User ""test"" 5";

            var compiler = CreateCompiler(new LensCompilerOptions());
            compiler.RegisterAssembly(typeof(System.Runtime.Serialization.DataMemberAttribute).Assembly);
            var user = compiler.Run(src);

            using (var stream = new System.IO.MemoryStream())
            {
                new System.Runtime.Serialization.Json.DataContractJsonSerializer(user.GetType()).WriteObject(stream, user);
                Assert.AreEqual("{\"user_name\":\"test\"}", System.Text.Encoding.UTF8.GetString(stream.ToArray()));
            }
        }
#endif

        [Test]
        public void DebuggableScript()
        {
            var opts = new LensCompilerOptions();
            opts.DebugSettings.Enabled = true;
            var type = CreateCompiler(opts).Compile(Use + "@Mark \"a\" 1\nfun test:int -> 1\ntest ()").Target.GetType();
            Assert.AreEqual(new[] {"a:1:Good"}, MarksOf(type.GetMethod("test")));
        }

        [Test]
        public void RegisteredAttributeType()
        {
            TestConfigured(c => c.RegisterType("Custom", typeof(MarkAttribute)), "@Custom\nfun test:int -> 1\ntest ()", 1);
        }

        [Test]
        public void RecordOfTheSameNameIsSkipped()
        {
            Test("record Obsolete\n    X : int\n\n@Obsolete\nfun test:int -> 1\n(new Obsolete 5).X", 5);
        }

        [Test]
        public void BindingErrors()
        {
            const string fun = "\nfun test:int -> 1";
            TestError("@Unknown" + fun, CompilerMessages.TypeNotFound);
            TestError("@String" + fun, CompilerMessages.AttributeTypeInvalid);
            TestError("record Rec\n    X : int\n\n@Rec" + fun, CompilerMessages.AttributeTypeInvalid);
            TestError(Use + "@AbstractMark" + fun, CompilerMessages.AttributeTypeInvalid);
            TestError(Use + "@ClassOnly" + fun, CompilerMessages.AttributeTargetMismatch);
            TestError("@Obsolete\n@Obsolete" + fun, CompilerMessages.AttributeDuplicated);
            TestError(Use + "@Mark 'a' 'b' 'c'" + fun, CompilerMessages.AttributeConstructorNotFound);
            TestError(Use + "@Mark foo" + fun, CompilerMessages.AttributeArgumentNotConstant);
            TestError(Use + "@Mark 1.5m" + fun, CompilerMessages.AttributeArgumentNotConstant);
            TestError(Use + "@Mark MarkAttribute::NotConstant" + fun, CompilerMessages.AttributeArgumentNotConstant);
            TestError(Use + "record Rec\n    X : int\n\n@Mark (typeof Rec)" + fun, CompilerMessages.AttributeArgumentNotConstant);
            TestError(Use + "@Mark MarkKind::Unknown" + fun, CompilerMessages.TypeIdentifierNotFound);
        }

        [Test]
        public void ErrorLocation()
        {
            TestErrorAt("let x = 1\n@String\nfun test:int -> 1", CompilerMessages.AttributeTypeInvalid, 2, 2, 2, 8);
        }

        [Test]
        public void EveryBadAttributeIsReported()
        {
            TestErrors("@String\n@Unknown\nfun test:int -> 1", CompilerMessages.AttributeTypeInvalid, CompilerMessages.TypeNotFound);
        }

        [Test]
        public void AttributeNameIsClassifiedAsType()
        {
            using (var analysis = new ScriptAnalyzer().Analyze("@Obsolete\nfun test:int -> 1"))
                Assert.AreEqual(TokenKind.Type, analysis.Tokens.Single(x => x.Text == "Obsolete").Kind);
        }

        [Test]
        public void SafeModeRestrictsAttributes()
        {
            var opts = new LensCompilerOptions {SafeMode = SafeMode.Blacklist};
            opts.SafeModeExplicitTypes.Add("System.ObsoleteAttribute");
            var ex = Assert.Throws<LensCompilerException>(() => Compile("@Obsolete\nfun test:int -> 1", opts));
            StringAssert.StartsWith(CompilerMessages.SafeModeIllegalType.Substring(0, 6), ex.Message);
        }
    }
}

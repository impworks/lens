using System.Linq;
using Lens.Analysis;
using Lens.Test.Internals;
using Lens.Translations;
using NUnit.Framework;

namespace Lens.Test.Features
{
    [TestFixture]
    internal class ObsoleteTest : TestBase
    {
        private const string Use = "use Lens.Test.Internals\n";
        private const string Obj = Use + "var o = new ObsoleteMembers ()\n";
        private const string Mark = "@Obsolete \"old\" true\n";

        /// <summary>
        /// Checks that the compiler and the editor both report the same single error.
        /// </summary>
        private static void AssertObsolete(string src)
        {
            var compiler = CreateCompiler(new LensCompilerOptions());
            Assert.Throws<LensCompilerException>(() => compiler.Compile(src));
            var compiled = compiler.Diagnostics.Where(x => x.Severity == DiagnosticSeverity.Error).Select(x => x.Message).ToArray();

            var analyzer = new ScriptAnalyzer();
            analyzer.AddReference(typeof(ObsoleteMembers).Assembly);
            using (var analysis = analyzer.Analyze(src))
            {
                var analysed = analysis.Diagnostics.Where(x => x.IsError).ToArray();
                Assert.AreEqual(compiled, analysed.Select(x => x.Message).ToArray());
                Assert.IsTrue(analysed.All(x => !x.Span.IsEmpty), "The error has no location!");
            }

            Assert.AreEqual(1, compiled.Length, string.Join(" | ", compiled));
            StringAssert.StartsWith(CompilerMessages.ObsoleteEntityMessage.Substring(0, 6), compiled[0]);
        }

        private static Diagnostic[] CompileWithDiagnostics(string src, object expected)
        {
            var compiler = CreateCompiler(new LensCompilerOptions());
            Assert.AreEqual(expected, compiler.Run(src));
            return compiler.Diagnostics.ToArray();
        }

        [TestCase("o.Method ()")]
        [TestCase("let f = o.Method\n1")]
        [TestCase("o.Property")]
        [TestCase("o.Property = 1")]
        [TestCase("o.Field")]
        [TestCase("o.Field = 1")]
        [TestCase("ObsoleteMembers::StaticMethod 1")]
        [TestCase("o.Event += (-> println \"\")")]
        [TestCase("o[1]")]
        [TestCase("o[1] = 2")]
        [TestCase("o.Overloaded 1")]
        [TestCase("o + o")]
        [TestCase("-o")]
        [TestCase("new ObsoleteMembers 1")]
        [TestCase("\"a\".ObsoleteExtension ()")]
        [TestCase("MarkKind::Bad")]
        [TestCase("let f = (x:int) -> o.Method ()\nf 1")]
        public void HostMembers(string src)
        {
            AssertObsolete(Obj + src);
        }

        [TestCase("new ObsoleteType ()")]
        [TestCase("ObsoleteType::Value")]
        [TestCase("typeof ObsoleteType")]
        [TestCase("null as ObsoleteType")]
        [TestCase("(new object ()) is ObsoleteType")]
        [TestCase("new List<ObsoleteType> ()")]
        [TestCase("new List<ObsoleteType[]> ()")]
        [TestCase("new ObsoleteGeneric<int> ()")]
        [TestCase("fun f:int (x:ObsoleteType[]) -> 1")]
        [TestCase("fun f:ObsoleteType -> null")]
        [TestCase("record Rec\n    X : ObsoleteType")]
        public void HostTypes(string src)
        {
            AssertObsolete(Use + src);
        }

        [TestCase("fun f:int (x:int) -> x\nf 1")]
        [TestCase("fun f:int (x:int) -> x\n1.f ()")]
        [TestCase("fun f:int (x:int) -> x\nlet g = f\n1")]
        [TestCase("pure fun f:int (x:int) -> x\nf 1")]
        [TestCase("fun f:int~ (x:int) ->\n    yield x\n\nf 1")]
        [TestCase("record Rec\n    X : int\n\nnew Rec 1")]
        [TestCase("record Rec\n    X : int\n\nfun f:int (x:Rec) -> 1")]
        [TestCase("record Rec\n    X : int\n\nlet x = 1 as object\nmatch x with\n    case Rec(X = 1) then 1\n    case _ then 2")]
        [TestCase("type Foo\n    Bar\n    Baz of int\n\nBar")]
        [TestCase("type Foo\n    Bar\n    Baz of int\n\nBaz 1")]
        public void Declarations(string src)
        {
            AssertObsolete(Mark + src);
        }

        [TestCase("(new Rec 1 2).X")]
        [TestCase("let r = new Rec 1 2\nr.X = 5")]
        [TestCase("let r = new Rec 1 2\nr.X += 5")]
        [TestCase("match new Rec 1 2 with\n    case Rec(X = 1) then 1\n    case _ then 2")]
        [TestCase("match new Rec 1 2 with\n    case Rec(X = x) then x\n    case _ then 2")]
        [TestCase("match new Rec 1 2 with\n    case Rec(X = _) then 1\n    case _ then 2")]
        public void RecordField(string src)
        {
            AssertObsolete("record Rec\n    @Obsolete \"old\" true\n    X : int\n    Y : int\n\n" + src);
        }

        [TestCase("Bar")]
        [TestCase("Baz 1")]
        [TestCase("new Baz 1")]
        [TestCase("match Qux as Foo with\n    case Baz of x then x\n    case _ then 2")]
        [TestCase("fun f:int (x:Bar) -> 1")]
        public void TypeLabel(string src)
        {
            AssertObsolete("type Foo\n    @Obsolete \"old\" true\n    Bar\n    @Obsolete \"old\" true\n    Baz of int\n    Qux\n\n" + src);
        }

        [TestCase("record Rec\n    @Obsolete \"old\" true\n    X : int\n    Y : int\n\n((new Rec 1 2) == (new Rec 1 2)) && (new Rec 1 2).Y == 2")]
        [TestCase("record Rec\n    @Obsolete\n    X : ObsoleteType\n    Y : int\n\n(new Rec null 2).Y == 2")]
        [TestCase("record Rec<T>\n    @Obsolete\n    X : ObsoleteGeneric<T>\n    Y : T\n\n(new Rec<int> null 2).Y == 2")]
        [TestCase("type Foo\n    @Obsolete\n    Bar of ObsoleteType\n    Baz of int\n\n(Baz 2).Tag == 2")]
        public void ObsoleteEntryDoesNotAffectOthers(string src)
        {
            var diagnostics = CompileWithDiagnostics(Use + src, true);
            Assert.IsEmpty(diagnostics, string.Join<Diagnostic>(" | ", diagnostics));
        }

        [Test]
        public void LabelCannotSoftenItsType()
        {
            const string type = "type Foo\n    @Obsolete \"own\"\n    Bar\n\nBar";
            AssertObsolete(Mark + type);

            var compiler = CreateCompiler(new LensCompilerOptions());
            compiler.Compile("@Obsolete \"inherited\"\n" + type);
            StringAssert.Contains("own", compiler.Diagnostics.Single().Message);
        }

        [Test]
        public void ImportedFunction()
        {
            TestErrorConfigured(
                c => c.RegisterFunction("f", typeof(ObsoleteMembers).GetMethod("StaticMethod")),
                "f 1",
                CompilerMessages.ObsoleteEntityMessage
            );
        }

        [TestCase("fun f:int (x:int) -> if x < 1 then 0 else f (x - 1)")]
        [TestCase("pure fun f:int (x:int) -> if x < 1 then 0 else f (x - 1)")]
        [TestCase("fun f:int~ (x:int) ->\n    yield from f (x - 1)")]
        [TestCase("record Rec\n    X : Rec")]
        [TestCase("record Rec<T>\n    X : T")]
        [TestCase("type Foo\n    Bar\n    Baz of Foo")]
        [TestCase("fun f:int (x:ObsoleteType) -> (new ObsoleteMembers 1).Method ()")]
        [TestCase("pure fun f:int (x:ObsoleteType) -> 1")]
        [TestCase("fun f:int~ (x:ObsoleteType) ->\n    yield (new ObsoleteMembers 1).Method ()")]
        public void ObsoleteCodeMayUseObsoleteCode(string src)
        {
            var diagnostics = CompileWithDiagnostics(Use + Mark + src + "\n\n1", 1);
            Assert.IsEmpty(diagnostics, string.Join<Diagnostic>(" | ", diagnostics));
        }

        [Test]
        public void CurrentOverloadIsNotReported()
        {
            Assert.IsEmpty(CompileWithDiagnostics(Obj + "o.Overloaded \"a\"", 42));
        }

#if NET_CORE
        [Test]
        public void CompilerMarkerIsNotReported()
        {
            Assert.IsEmpty(CompileWithDiagnostics(Use + "(new RequiredMembers ()).X", 0));
        }
#endif

        [Test]
        public void WarningDoesNotStopCompilation()
        {
            // the lambda matters: a body with diagnostics used to be left without its closures
            var diagnostics = CompileWithDiagnostics(Obj + "let f = (x:int) -> x + o.Warned () + o.WarnedSilently\nf 1", 6);

            Assert.AreEqual(2, diagnostics.Length);
            Assert.IsTrue(diagnostics.All(x => x.Severity == DiagnosticSeverity.Warning));
            StringAssert.Contains("careful", diagnostics[0].Message);
            StringAssert.StartsWith(CompilerMessages.ObsoleteEntity.Substring(0, 6), diagnostics[1].Message);
        }

        [Test]
        public void ShorthandAssignmentIsReportedOnce()
        {
            AssertObsolete(Obj + "o.Property += 1");
        }

        [Test]
        public void EveryUseIsReported()
        {
            TestErrors(Obj + "o.Method ()\no.Field", CompilerMessages.ObsoleteEntityMessage, CompilerMessages.ObsoleteEntityMessage);
        }

        [Test]
        public void MessageWithBraces()
        {
            var ex = Assert.Throws<LensCompilerException>(() => Compile(Obj + "o.Method ()"));
            StringAssert.Contains("no {braces}", ex.FullMessage);
            Assert.AreEqual("3:1", ex.StartLocation?.ToString());
        }

        [Test]
        public void TypeArgumentLocation()
        {
            TestErrorAt(Use + "new List<ObsoleteType> ()", CompilerMessages.ObsoleteEntityMessage, 2, 10, 2, 22);
        }
    }
}

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Lens.SyntaxTree;
using Lens.SyntaxTree.ControlFlow;
using Lens.Translations;
using NUnit.Framework;

namespace Lens.Test.Features
{
    /// <summary>
    /// The 'with' expression: a block in which the members of a value, or the static members of a
    /// type, are named without saying what they are members of.
    /// </summary>
    [TestFixture]
    internal class WithExpressionTest : TestBase
    {
        #region Parsing

        private static WithNode With(NodeBase expr, bool returnsBody, params NodeBase[] body)
        {
            return new WithNode {Expression = expr, ReturnsBody = returnsBody, Body = Expr.Block(body)};
        }

        private static WithNode WithType(string type, bool returnsBody, params NodeBase[] body)
        {
            return new WithNode {StaticType = type, ReturnsBody = returnsBody, Body = Expr.Block(body)};
        }

        [Test]
        public void ParsingDo()
        {
            TestParser("with x do y", With(Expr.Get("x"), false, Expr.Get("y")));
        }

        [Test]
        public void ParsingGet()
        {
            TestParser("with x get y", With(Expr.Get("x"), true, Expr.Get("y")));
        }

        [Test]
        public void ParsingBlocks()
        {
            TestParser(
                "with x do\n    a = 1\n    b",
                With(Expr.Get("x"), false, Expr.Set("a", Expr.Int(1)), Expr.Get("b"))
            );

            TestParser(
                "with x get\n    a = 1\n    b",
                With(Expr.Get("x"), true, Expr.Set("a", Expr.Int(1)), Expr.Get("b"))
            );
        }

        [Test]
        public void ParsingTypes()
        {
            TestParser("with type Foo do y", WithType("Foo", false, Expr.Get("y")));
            TestParser("with type Foo.Bar<int> get y", WithType("Foo.Bar<int>", true, Expr.Get("y")));
        }

        [Test]
        public void ParsingACallAsTheArgument()
        {
            // 'get' ends the argument rather than being passed to the call
            TestParser(
                "with make 1 get y",
                With(Expr.Invoke("make", Expr.Int(1)), true, Expr.Get("y"))
            );
        }

        [Test]
        public void ParsingNested()
        {
            TestParser(
                "with a get with b do c",
                With(Expr.Get("a"), true, With(Expr.Get("b"), false, Expr.Get("c")))
            );
        }

        [Test]
        public void ParsingAsAValue()
        {
            TestParser(
                "let r = with x get y",
                Expr.Let("r", With(Expr.Get("x"), true, Expr.Get("y")))
            );
        }

        [Test]
        public void ParsingGetAsAnOrdinaryName()
        {
            TestParser("get 1", Expr.Invoke("get", Expr.Int(1)));
            TestParser("with x get get", With(Expr.Get("x"), true, Expr.Get("get")));
        }

        #endregion

        #region The 'do' form

        [Test]
        public void DoReturnsItsArgument()
        {
            var src = @"
let sb = with new System.Text.StringBuilder () do
    Append ""a""
    Append ""b""
sb.ToString ()
";
            Test(src, "ab");
        }

        [Test]
        public void DoInitializesProperties()
        {
            var src = @"
let kitty = with new Lens.Test.Features.WithSample () do
    Name = ""Darla""
    Level = 9001
    IsCute = true
kitty.Name + "":"" + kitty.Level.ToString () + "":"" + kitty.IsCute.ToString ()
";
            Test(src, "Darla:9001:True");
        }

        [Test]
        public void DoOnASingleLine()
        {
            var src = @"
let kitty = with new Lens.Test.Features.WithSample () do Name = ""Darla""
kitty.Name
";
            Test(src, "Darla");
        }

        [Test]
        public void DoEvaluatesItsArgumentOnce()
        {
            var src = @"
Lens.Test.Features.WithSample::Made = 0
with Lens.Test.Features.WithSample::Make () do
    Name = ""a""
    Level = 1
    IsCute = true
Lens.Test.Features.WithSample::Made
";
            Test(src, 1);
        }

        [Test]
        public void DoOnATypeReturnsUnit()
        {
            var src = @"
with type Lens.Test.Features.WithSample do
    Counter = 5
    Counter += 2
Lens.Test.Features.WithSample::Counter
";
            Test(src, 7);
        }

        [Test]
        public void DoAsAStatementLeavesNothingBehind()
        {
            var src = @"
let kitty = new Lens.Test.Features.WithSample ()
for i in 1..4 do
    with kitty do
        Level += i
kitty.Level
";
            Test(src, 6);
        }

        #endregion

        #region The 'get' form

        [Test]
        public void GetReturnsTheValueOfTheBlock()
        {
            var src = @"
let kitty = new Lens.Test.Features.WithSample ()
kitty.Name = ""Darla""
with kitty get Name.Length
";
            Test(src, 5);
        }

        [Test]
        public void GetOnACall()
        {
            var src = @"
fun doSomething:Lens.Test.Features.WithSample ->
    let result = new Lens.Test.Features.WithSample ()
    result.One = 1
    result.Two = 2
    result

var result = with doSomething () get One + Two
result
";
            Test(src, 3);
        }

        [Test]
        public void GetWithABlock()
        {
            var src = @"
let kitty = new Lens.Test.Features.WithSample ()
with kitty get
    Name = ""Darla""
    Level = 3
    Name + Level.ToString ()
";
            Test(src, "Darla3");
        }

        [Test]
        public void GetInsideAnExpression()
        {
            var src = @"
let kitty = new Lens.Test.Features.WithSample ()
kitty.Level = 40
(with kitty get Level) + 2
";
            Test(src, 42);
        }

        [Test]
        public void GetAsAnArgument()
        {
            var src = @"
let kitty = new Lens.Test.Features.WithSample ()
kitty.One = 10
kitty.Two = 20
Math::Max (with kitty get One) (with kitty get Two)
";
            Test(src, 20);
        }

        [Test]
        public void GetAsAFunctionBody()
        {
            var src = @"
fun describe:string (x:Lens.Test.Features.WithSample) -> with x get Name + ""!""

let kitty = new Lens.Test.Features.WithSample ()
kitty.Name = ""Darla""
describe kitty
";
            Test(src, "Darla!");
        }

        #endregion

        #region Types

        [Test]
        public void EnumMembers()
        {
            var src = @"
use System.Text.RegularExpressions
with type RegexOptions get Multiline | Compiled | IgnoreCase
";
            Test(src, RegexOptions.Multiline | RegexOptions.Compiled | RegexOptions.IgnoreCase);
        }

        [Test]
        public void StaticMethods()
        {
            Test("with type Math get Max (Abs (-5)) 3", 5);
        }

        [Test]
        public void StaticFieldsAndProperties()
        {
            var src = @"
with type Lens.Test.Features.WithSample get
    Counter = 10
    StaticName = ""x""
    StaticName + Counter.ToString ()
";
            Test(src, "x10");
        }

        [Test]
        public void TypeAlias()
        {
            Test(@"with type string get Concat ""a"" ""b""", "ab");
        }

        [Test]
        public void GenericType()
        {
            var src = @"
with type Lens.Test.Features.WithGenericSample<int> get
    Value = 21
    Twice ()
";
            Test(src, 42);
        }

        [Test]
        public void TypeFrameDoesNotOfferInstanceMembers()
        {
            var src = @"
let Name = ""outer""
with type Lens.Test.Features.WithSample get Name
";
            Test(src, "outer");
        }

        [Test]
        public void ValueFrameDoesNotOfferStaticMembers()
        {
            var src = @"
let Counter = ""outer""
with new Lens.Test.Features.WithSample () get Counter
";
            Test(src, "outer");
        }

        #endregion

        #region Members

        [Test]
        public void Fields()
        {
            var src = @"
let kitty = with new Lens.Test.Features.WithSample () do
    Field = 5
    Field += 1
kitty.Field
";
            Test(src, 6);
        }

        [Test]
        public void MethodsWithAndWithoutArguments()
        {
            var src = @"
with new Lens.Test.Features.WithSample () get
    Level = 5
    Raise 10
    Raise ()
    Level
";
            Test(src, 16);
        }

        [Test]
        public void VariadicMethod()
        {
            Test(@"with type string get Format ""{0}-{1}"" 1 2", "1-2");
        }

        [Test]
        public void GenericMethod()
        {
            var src = @"
with new Lens.Test.Features.WithSample () get Echo<string> ""a""
";
            Test(src, "a");
        }

        [Test]
        public void MethodAsAValue()
        {
            var src = @"
let kitty = new Lens.Test.Features.WithSample ()
kitty.Level = 1
let fx = with kitty get Raise<int>
fx 4
kitty.Level
";
            Test(src, 5);
        }

        [Test]
        public void PartialApplication()
        {
            var src = @"
let fx = with type Math get Max _ 10
fx 3
";
            Test(src, 10);
        }

        [Test]
        public void DelegateMember()
        {
            var src = @"
with new Lens.Test.Features.WithSample () get
    Callback = (x:int -> x * 2)
    Callback 21
";
            Test(src, 42);
        }

        [Test]
        public void Events()
        {
            var src = @"
var count = 0
let obj = new Lens.Test.Features.EventSample ()
var handler = ((s e) -> count += 1) as EventHandler
with obj do
    Basic += handler
    RaiseBasic ()
    RaiseBasic ()
    Basic -= handler
    RaiseBasic ()
count
";
            Test(src, 2);
        }

        [Test]
        public void ArrayLength()
        {
            Test("with new [1; 2; 3] get Length", 3);
        }

        [Test]
        public void RecordFields()
        {
            var src = @"
record Point
    X : int
    Y : int

let p = new Point 1 2
with p get X + Y
";
            Test(src, 3);
        }

        [Test]
        public void RecordFieldsAreAssignable()
        {
            var src = @"
record Point
    X : int
    Y : int

let p = with new Point 1 2 do
    X = 10
    Y += 5
p.X + p.Y
";
            Test(src, 17);
        }

        [Test]
        public void MemberByRef()
        {
            var src = @"
with new Lens.Test.Features.WithSample () get
    Field = 1
    Lens.Test.Features.WithSample::Increment (ref Field)
    Field
";
            Test(src, 2);
        }

        [Test]
        public void ExtensionMethodsAreNotOffered()
        {
            var src = @"
use System.Linq
with new [1; 2; 3] get Count ()
";
            TestError(src, CompilerMessages.FunctionNotFound);
        }

        [Test]
        public void ExtensionMethodsStillWorkOnMembers()
        {
            var src = @"
use System.Linq
with new Lens.Test.Features.WithSample () get
    Items = new [1; 2; 3]
    Items.Count ()
";
            Test(src, 3);
        }

        #endregion

        #region Value types

        [Test]
        public void StructVariableIsModifiedInPlace()
        {
            var src = @"
var p = new Lens.Test.Features.WithPoint ()
with p do
    X = 5
    Y = 6
p.X + p.Y
";
            Test(src, 11);
        }

        [Test]
        public void StructValueIsReturnedModified()
        {
            var src = @"
let p = with new Lens.Test.Features.WithPoint () do
    X = 5
    Y = 6
p.X + p.Y
";
            Test(src, 11);
        }

        [Test]
        public void StructMethod()
        {
            var src = @"
var p = new Lens.Test.Features.WithPoint ()
with p get
    X = 3
    Y = 4
    Sum ()
";
            Test(src, 7);
        }

        [Test]
        public void PrimitiveValue()
        {
            Test(@"with 42 get ToString ()", "42");
        }

        #endregion

        #region Name resolution

        [Test]
        public void OuterNamesAreStillVisible()
        {
            var src = @"
fun twice:int (x:int) -> x * 2

let bonus = 3
let kitty = new Lens.Test.Features.WithSample ()
with kitty do
    Level = twice bonus
kitty.Level
";
            Test(src, 6);
        }

        [Test]
        public void GlobalPropertiesAreStillVisible()
        {
            TestConfigured(
                ctx => ctx.RegisterProperty("Bonus", () => 7),
                @"
let kitty = new Lens.Test.Features.WithSample ()
with kitty get
    Level = Bonus
    Level + 1
",
                8
            );
        }

        [Test]
        public void MemberShadowsOuterVariable()
        {
            var src = @"
let Name = ""outer""
let kitty = new Lens.Test.Features.WithSample ()
kitty.Name = ""inner""
with kitty get Name
";
            Test(src, "inner");
        }

        [Test]
        public void MemberShadowsOuterFunction()
        {
            var src = @"
fun Raise:int (x:int) -> 100

with new Lens.Test.Features.WithSample () get
    Raise 5
    Level
";
            Test(src, 5);
        }

        [Test]
        public void VariableDeclaredInsideShadowsMember()
        {
            var src = @"
let kitty = new Lens.Test.Features.WithSample ()
kitty.Name = ""member""
with kitty get
    let Name = ""local""
    Name
";
            Test(src, "local");
        }

        [Test]
        public void LambdaArgumentShadowsMember()
        {
            var src = @"
let kitty = new Lens.Test.Features.WithSample ()
kitty.Level = 100
with kitty get
    let fx = (Level:int -> Level + 1)
    fx 1
";
            Test(src, 2);
        }

        [Test]
        public void ArgumentIsResolvedOutsideTheBlock()
        {
            var src = @"
let Name = new Lens.Test.Features.WithSample ()
Name.Name = ""Darla""
with Name get Name
";
            Test(src, "Darla");
        }

        [Test]
        public void TheArgumentCanStillBeNamed()
        {
            var src = @"
let kitty = new Lens.Test.Features.WithSample ()
with kitty do
    kitty.Name = ""a""
    Name = Name + kitty.Name
kitty.Name
";
            Test(src, "aa");
        }

        [Test]
        public void GetIsAnOrdinaryNameElsewhere()
        {
            var src = @"
let get = 5
fun do_get:int (get:int) -> get + 1
do_get get
";
            Test(src, 6);
        }

        #endregion

        #region Nesting

        [Test]
        public void NestedBlocksResolveFromTheInside()
        {
            var src = @"
let a = new Lens.Test.Features.WithSample ()
a.Name = ""outer""
a.Level = 1

let b = new Lens.Test.Features.WithOther ()
b.Name = ""inner""

with a get
    with b get
        Name + Level.ToString ()
";
            Test(src, "inner1");
        }

        [Test]
        public void NestedArgumentIsAMemberOfTheOuterBlock()
        {
            var src = @"
let a = new Lens.Test.Features.WithSample ()
a.Name = ""Darla""
with a get
    with Name get Length
";
            Test(src, 5);
        }

        [Test]
        public void NestedTypeAndValue()
        {
            var src = @"
let kitty = new Lens.Test.Features.WithSample ()
with type Math get
    with kitty get
        Level = Max 3 4
        Level
";
            Test(src, 4);
        }

        [Test]
        public void NestedDoBlocksBuildATree()
        {
            var src = @"
let parent = with new Lens.Test.Features.WithSample () do
    Name = ""parent""
    Child = with new Lens.Test.Features.WithSample () do
        Name = ""child""
        Level = 2
    Level = 1
parent.Name + parent.Level.ToString () + parent.Child.Name + parent.Child.Level.ToString ()
";
            Test(src, "parent1child2");
        }

        #endregion

        #region Closures and state machines

        [Test]
        public void LambdaCapturesTheTarget()
        {
            var src = @"
let kitty = new Lens.Test.Features.WithSample ()
let fx = with kitty get (x:int -> x + Level)
kitty.Level = 10
fx 1
";
            Test(src, 11);
        }

        [Test]
        public void LambdaAssignsThroughTheTarget()
        {
            var src = @"
let kitty = new Lens.Test.Features.WithSample ()
let fx = with kitty get (x:int -> Level = x)
fx 5
kitty.Level
";
            Test(src, 5);
        }

        [Test]
        public void InsideALoopWithClosures()
        {
            var src = @"
var funcs = new List<Func<int>> ()
for i in 1..4 do
    let item = new Lens.Test.Features.WithSample ()
    item.Level = i
    with item do
        funcs.Add (-> Level * 10)

funcs[0] () + funcs[1] () + funcs[2] ()
";
            Test(src, 60);
        }

        [Test]
        public void InsideAnIterator()
        {
            var src = @"
use System.Linq

fun levels:IEnumerable<int> (x:Lens.Test.Features.WithSample) ->
    with x do
        yield Level
        Level += 1
        yield Level
    yield 100

let kitty = new Lens.Test.Features.WithSample ()
kitty.Level = 1
(levels kitty).Sum ()
";
            Test(src, 103);
        }

        [Test]
        public void AwaitInsideDo()
        {
            var src = @"
use System.Threading.Tasks

fun build:Task<Lens.Test.Features.WithSample> ->
    let result = with new Lens.Test.Features.WithSample () do
        Level = await Task::FromResult 5
        Name = await Task::FromResult ""Darla""
    result

(build ()).Result.Name + (build ()).Result.Level.ToString ()
";
            Test(src, "Darla5");
        }

        [Test]
        public void AwaitInsideGet()
        {
            var src = @"
use System.Threading.Tasks

fun total:Task<int> (x:Lens.Test.Features.WithSample) ->
    let sum = with x get
        One = await Task::FromResult 1
        Two = await Task::FromResult 2
        One + Two
    sum + 1

(total (new Lens.Test.Features.WithSample ())).Result
";
            Test(src, 4);
        }

        [Test]
        public void AwaitInsideStatement()
        {
            var src = @"
use System.Threading.Tasks

fun fill:Task<int> (x:Lens.Test.Features.WithSample) ->
    with x do
        One = await Task::FromResult 1
        Two = await Task::FromResult 2
    with type Lens.Test.Features.WithSample do
        Counter = await Task::FromResult 3
    x.One + x.Two + Lens.Test.Features.WithSample::Counter

(fill (new Lens.Test.Features.WithSample ())).Result
";
            Test(src, 6);
        }

        [Test]
        public void AwaitInTheArgument()
        {
            var src = @"
use System.Threading.Tasks

fun nameOf:Task<string> ->
    with await Task::FromResult (new Lens.Test.Features.WithSample ()) get
        Name = ""Darla""
        Name

(nameOf ()).Result
";
            Test(src, "Darla");
        }

        #endregion

        #region Errors

        [Test]
        public void ErrorUnknownName()
        {
            var src = @"
with new Lens.Test.Features.WithSample () do
    Nonexistent = 1
";
            TestErrorAt(src, CompilerMessages.VariableNotFound, 3, 5, 3, 20);
        }

        [Test]
        public void ErrorUnknownNameRead()
        {
            var src = @"with new Lens.Test.Features.WithSample () get Nonexistent";
            TestErrorAt(src, CompilerMessages.IdentifierNotFound, 1, 47, 1, 58);
        }

        [Test]
        public void ErrorMemberTypeMismatch()
        {
            var src = @"
with new Lens.Test.Features.WithSample () do
    Level = ""a""
";
            TestErrorAt(src, CompilerMessages.ImplicitCastImpossible, 3, 5, 3, 16);
        }

        [Test]
        public void ErrorMemberArgumentsMismatch()
        {
            var src = @"
with new Lens.Test.Features.WithSample () do
    Raise ""a"" ""b""
";
            TestErrorAt(src, CompilerMessages.TypeMethodArgumentsMismatch, 3, 5, 3, 18);
        }

        [Test]
        public void ErrorStaticMemberArgumentsMismatch()
        {
            TestError(@"with type Math get Max ""a""", CompilerMessages.TypeMethodArgumentsMismatch);
        }

        [Test]
        public void ErrorReadOnlyMember()
        {
            var src = @"
with new Lens.Test.Features.WithSample () do
    ReadOnly = 1
";
            TestError(src, CompilerMessages.PropertyNoSetter);
        }

        [Test]
        public void ErrorUnknownType()
        {
            TestError("with type Nonexistent get 1", CompilerMessages.TypeNotFound);
        }

        [Test]
        public void ErrorVoidArgument()
        {
            var src = @"
with (Lens.Test.Features.WithSample::Nothing ()) do
    1
";
            TestError(src, CompilerMessages.ExpressionVoid);
        }

        [Test]
        public void ErrorNullArgument()
        {
            TestError("with null get ToString ()", CompilerMessages.ExpressionNull);
        }

        [Test]
        public void ErrorEventRead()
        {
            var src = @"
with new Lens.Test.Features.EventSample () get Basic
";
            TestError(src, CompilerMessages.EventAsExpr);
        }

        [Test]
        public void EveryBrokenStatementIsReported()
        {
            var src = @"
with new Lens.Test.Features.WithSample () do
    Level = ""a""
    Name = ""ok""
    Nonexistent = 1
";
            TestErrors(src, CompilerMessages.ImplicitCastImpossible, CompilerMessages.VariableNotFound);
        }

        [Test]
        public void ErrorMissingKeyword()
        {
            TestError("with x Name", ParserMessages.WithKeywordExpected);
        }

        [Test]
        public void ErrorMissingArgument()
        {
            TestError("with do 1", ParserMessages.WithArgumentExpected);
        }

        [Test]
        public void ErrorMissingType()
        {
            TestError("with type do 1", ParserMessages.WithTypeExpected);
        }

        [Test]
        public void ErrorMissingBody()
        {
            TestError("let x = 1\nwith x do", ParserMessages.WithBodyExpected);
        }

        [Test]
        public void ErrorMissingBodyAfterGet()
        {
            TestError("let x = 1\n(with x get)", ParserMessages.WithBodyExpected);
        }

        #endregion
    }

    #region Samples

    public class WithSample
    {
        public string Name { get; set; }
        public int Level { get; set; }
        public bool IsCute { get; set; }
        public int One { get; set; }
        public int Two { get; set; }
        public int ReadOnly => 1;
        public WithSample Child { get; set; }
        public int[] Items { get; set; }
        public Func<int, int> Callback { get; set; }

        public int Field;

        public static int Counter;
        public static int Made;
        public static string StaticName { get; set; }

        public static WithSample Make()
        {
            Made++;
            return new WithSample();
        }

        public void Raise()
        {
            Level++;
        }

        public void Raise(int by)
        {
            Level += by;
        }

        public T Echo<T>(T value)
        {
            return value;
        }

        public static void Increment(ref int value)
        {
            value++;
        }

        public static void Nothing()
        {
        }
    }

    public class WithOther
    {
        public string Name { get; set; }
    }

    public static class WithGenericSample<T>
    {
        public static int Value;

        public static int Twice()
        {
            return Value * 2;
        }
    }

    public struct WithPoint
    {
        public int X;
        public int Y;

        public int Sum()
        {
            return X + Y;
        }
    }

    #endregion
}

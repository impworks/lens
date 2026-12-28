using Lens.Translations;
using NUnit.Framework;

namespace Lens.Test.Features
{
    [TestFixture]
    internal class LambdasInferenceTest : TestBase
    {
        [Test]
        public void Linq1()
        {
            var src = @"new [1; 2; 3; 4; 5].Where (a -> a > 2)";
            Test(src, new[] {3, 4, 5});
        }

        [Test]
        public void Linq2()
        {
            var src = @"
Enumerable::Range 1 10
    |> Where x -> x % 2 == 0
    |> Select x -> x * 2";

            var result = new[] {4, 8, 12, 16, 20};
            Test(src, result);
        }

        [Test]
        public void LambdaImplicitType1()
        {
            var src = @"
fun process:int (data:int[] check:Predicate<int>) ->
    var count = 0
    for x in data do
        if check x then count = count + 1
    count

process
    <| new [1; 2; 3; 4; 5]
    <| x -> x.odd()
";
            Test(src, 3);
        }

        [Test]
        public void LambdaImplicitType2()
        {
            var src = @"
fun collect:string[] (act:Func<string, int, string~>) ->
    let data = act ""test"" 5
    data
        |> Reverse ()
        |> ToArray ()

collect
    <| (str count) ->
        Enumerable::Repeat str count
            |> Select (x i) -> x + (i+1).ToString()
";
            Test(src, new[] {"test5", "test4", "test3", "test2", "test1"});
        }

        [Test]
        public void LambdaComposition()
        {
            var src = @"
let coeff = 2
let fx = int::Parse<string> :> (x -> x + coeff)
fx ""5""
";

            Test(src, 7);
        }

        [Test]
        public void LambdaCompositionInsanity()
        {
            var src = @"
let multiplier = (x:int y:int) -> x * y
let inv = (a:string b:string) -> b + a

// partially apply multiplier
let doubler = multiplier 2 _

// compose functions together
let invParse = inv :> int::Parse :> doubler :> (x -> println x)

invParse ""1"" ""2""
";
            Test(src, null);
        }

        [Test]
        public void LambdaVarAssignment()
        {
            var src = @"
var fx : Func<string, int, bool>
fx = (data count) -> data.Length > count
new [
    fx ""test"" 3
    fx ""test"" 5
]
";
            Test(src, new[] {true, false});
        }

        [Test]
        public void LambdaFieldAssignment()
        {
            var src = @"
record Test
    Fx : Func<int, string>

var holder = new Test ()
holder.Fx = a -> ""test"" + ((a * 2).ToString ())
holder.Fx 21
";
            Test(src, "test42");
        }

        [Test]
        public void LambdaIndexAssignment()
        {
            var src = @"
var fxs = new [ ((x:int y:int) -> x + y) ]
fxs[0] = (x y) -> x * y
fxs[0] 2 3
";
            Test(src, 6);
        }

        [Test]
        public void LambdaConstructor()
        {
            var src = @"
record Test
    Fx : Func<int, string>

var holder = new Test (a -> ""test"" + ((a * 2).ToString ()))
holder.Fx 21
";
            Test(src, "test42");
        }

        [Test]
        public void LambdaCast1()
        {
            var src = @"
var test = ((a b) -> a + b) as Func<int, int, int>
test 1 2
";
            Test(src, 3);
        }

        [Test]
        public void LambdaCast2()
        {
            var src = @"
var fx = (x -> x % 3 <> 0) as Predicate<int>
var data = new [1; 2; 3; 4; 5; 6]
Array::FindAll data fx
";
            Test(src, new[] {1, 2, 4, 5});
        }

        [Test]
        public void MultiDefinitionInference()
        {
            var src = @"
var a, b: Func<int, int>
a = x -> x + 2
a 10
";
            Test(src, 12);
        }

        [Test]
        public void LambdaReturnValueCastError()
        {
            // Currently lambda objects are strictly typed.
            // Additional code is not emitted to convert an in-place instance of Func<int> to Func<object>
            // This behaviour might be subject to change in later versions to match that of C#

            var src = @"
fun test:string (x:Func<object>) ->
    var res = x ()
    ""result="" + (res.ToString ())

test (-> 1)
";
            TestError(src, CompilerMessages.FunctionNotFound);
        }

        [Test]
        public void LambdaReturnValueUncastableError()
        {
            var src = @"
fun test:string (x:Func<int, int>) ->
    var res = x 1
    ""result="" + (res.ToString ())

test (x -> true)
";
            TestError(src, CompilerMessages.CastDelegateReturnTypesMismatch);
        }

        [Test]
        public void LambdaUninferredError()
        {
            var src = @"
var test = (a b) -> a + b
test 1 2
";
            TestError(src, CompilerMessages.LambdaArgTypeUnknown);
        }

        [Test]
        public void LambdaArgsTypeMismatchError()
        {
            var src = @"
fun invoker:string (act:Func<int,int,int>) ->
    fmt ""result = {0}"" (act ""1"" 2)

invoker ((x y) -> x + y)
";
            TestError(src, CompilerMessages.ArgumentTypeMismatch);
        }

        [Test]
        public void LambdaArgsCountMismatchError()
        {
            var src = @"
fun invoker:string (act:Func<int,int>) ->
    fmt ""result = {0}"" (act 1 2)

invoker (x -> x + 1)
";
            TestError(src, CompilerMessages.DelegateArgumentsCountMismatch);
        }

        #region Declarations with a type and a value

        [Test]
        public void LambdaTypedDeclaration()
        {
            Test("let f: Func<int, int> = x -> x + 1\nf 1", 2);
            Test("var f: Predicate<int> = x -> x > 1\nf 2", true);
        }

        [Test]
        public void TypedDeclarationConvertsItsValue()
        {
            Test("let x: double = 1\nx / 2", 0.5);
            Test("var x: object = 1\nx = \"a\"\nx", "a");
            Test("let x: string = null\nx ?? \"none\"", "none");
            Test("let x: int = 1\nx + 1", 2);
            Test("let x: int? = 1\nx.Value", 1);
        }

        [Test]
        public void TypedDeclarationMismatchError()
        {
            TestError("let x: int = \"a\"\nx", CompilerMessages.IdentifierTypeMismatch);
            TestError("let x: int = null\nx", CompilerMessages.IdentifierTypeMismatch);
        }

        [Test]
        public void TypedDeclarationInAsyncFunction()
        {
            Test(@"
use System.Threading.Tasks
fun get:Task<int> ->
    let fs: Func<int, int>[] = new [x -> x + 1]
    let r: double = await (Task::FromResult 2)
    (fs[0]) (r as int)

(get ()).Result", 3);
        }

        #endregion

        #region Containers

        [Test]
        public void LambdaInArray()
        {
            var src = @"
var handlers: Func<int, int>[] = new [
    x -> x + 1
    x -> x * 2
]
new [ (handlers[0]) 10; (handlers[1]) 10 ]";
            Test(src, new[] {11, 20});
        }

        [Test]
        public void LambdaInArrayCapturesLocals()
        {
            var src = @"
let k = 5
var handlers: Func<int, int>[] = new [x -> x + k; (x:int) -> x * k]
new [ (handlers[0]) 10; (handlers[1]) 10 ]";
            Test(src, new[] {15, 50});
        }

        [Test]
        public void LambdaInList()
        {
            Test("let fs: List<Func<int, int>> = new [[x -> x + 1]]\n(fs[0]) 1", 2);
        }

        [Test]
        public void LambdaInInterfaceTypedContainer()
        {
            Test("let fs: IList<Func<int, int>> = new [x -> x + 1]\n(fs[0]) 1", 2);
            Test("let fs: IEnumerable<Func<int, int>> = new [[x -> x + 1]]\n(fs.First ()) 1", 2);
            Test("let fs: IDictionary<string, Func<int, int>> = new { \"a\" => x -> x + 1 }\n(fs[\"a\"]) 1", 2);
        }

        [Test]
        public void LambdaInDictionary()
        {
            var src = @"
let fs: Dictionary<string, Func<int, int>> = new {
    ""inc"" => x -> x + 1
    ""dbl"" => x -> x * 2
}
new [ (fs[""inc""]) 10; (fs[""dbl""]) 10 ]";
            Test(src, new[] {11, 20});
        }

        [Test]
        public void LambdaInTuple()
        {
            Test("let t: Tuple<int, Func<int, int>> = new (3; x -> x + 1)\nt.Item2 t.Item1", 4);
        }

        [Test]
        public void LambdaInMultiDimArray()
        {
            var src = @"
let fs: Func<int, int>[2d] = new @[[x -> x + 1; x -> x + 2]; [x -> x + 3; x -> x + 4]]
(fs[1; 0]) 10";
            Test(src, 13);
        }

        [Test]
        public void LambdaInNestedContainers()
        {
            Test("let fs: Func<int, int>[][] = new [new [x -> x + 1]; new [x -> x * 2]]\n(fs[1][0]) 10", 20);
            Test("let fs: Dictionary<string, List<Tuple<int, Func<int, int>>>> = new { \"a\" => new [[new (3; x -> x + 1)]] }\nlet t = fs[\"a\"][0]\nt.Item2 t.Item1", 4);
        }

        [Test]
        public void LambdaInContainerBecomesTheDeclaredDelegate()
        {
            Test("let ps: Predicate<int>[] = new [x -> x > 1; (x:int) -> x > 2]\n(ps[1].GetType ()).Name", "Predicate`1");
        }

        [Test]
        public void LambdaInContainerAssignment()
        {
            Test("var fs: Func<int, int>[]\nfs = new [x -> x + 1]\n(fs[0]) 1", 2);
            Test("var fs = new [new [(x:int) -> x]]\nfs[0] = new [x -> x + 1]\n(fs[0][0]) 1", 2);
            Test("record Holder\n    Fs : Func<int, int>[]\n\nvar h = new Holder ()\nh.Fs = new [x -> x + 1]\n(h.Fs[0]) 1", 2);
        }

        [Test]
        public void LambdaInContainerCast()
        {
            Test("let fs = (new [x -> x + 1]) as Func<int, int>[]\n(fs[0]) 1", 2);
        }

        [TestCase("var v: {0}\nv = {1}", "v")]
        [TestCase("var h = new Lens.Test.Internals.HandlerHolder ()\nh.Field = {1}", "h.Field")]
        [TestCase("var h = new Lens.Test.Internals.HandlerHolder ()\nh.Property = {1}", "h.Property")]
        [TestCase("Lens.Test.Internals.HandlerHolder::StaticField = {1}", "Lens.Test.Internals.HandlerHolder::StaticField")]
        [TestCase("Lens.Test.Internals.HandlerHolder::StaticProperty = {1}", "Lens.Test.Internals.HandlerHolder::StaticProperty")]
        [TestCase("var a = new {0}[1]\na[0] = {1}", "a[0]")]
#if !NET_CLASSIC
        [TestCase("var a = new {0}[2]\na[^1] = {1}", "a[1]")]
#endif
        [TestCase("var a = new [[ null as {0} ]]\na[0] = {1}", "a[0]")]
        [TestCase("var a = new Dictionary<string, {0}> ()\na[\"k\"] = {1}", "a[\"k\"]")]
        [TestCase("var v: {0}\nlet set = -> v = {1}\nset ()", "v")]
        public void LambdaInContainerAssignedToALocation(string assignment, string location)
        {
            var src = assignment.Replace("{0}", "Func<int, int>[]").Replace("{1}", "new [x -> x + 1; x -> x * 2]");
            Test(src + "\nlet r = " + location + "\n(r[1]) 10", 20);
        }

        [TestCase("Func<int, int>[]", "new [x -> x + 1]", "(v[0]) 10")]
        [TestCase("List<Func<int, int>>", "new [[x -> x + 1]]", "(v[0]) 10")]
        [TestCase("Dictionary<string, Func<int, int>>", "new { \"a\" => x -> x + 1 }", "(v[\"a\"]) 10")]
        [TestCase("Tuple<string, Func<int, int>>", "new (\"a\"; x -> x + 1)", "v.Item2 10")]
        [TestCase("Func<int, int>[][]", "new [new [x -> 1; x -> x + 1]]", "(v[0][1]) 10")]
        [TestCase("List<List<Func<int, int>>>", "new [[new [[x -> x + 1]]]]", "(v[0][0]) 10")]
        [TestCase("Dictionary<string, Func<int, int>[]>", "new { \"a\" => new [x -> x + 1] }", "(v[\"a\"][0]) 10")]
        [TestCase("Tuple<int, Tuple<int, Func<int, int>>>", "new (1; new (2; x -> x + 1))", "v.Item2.Item2 10")]
        public void EveryContainerTakesItsLambdaTypesFromTheLocation(string type, string value, string use)
        {
            Test($"var v: {type} = {value}\n{use}", 11);
            Test($"var v: {type}\nv = {value}\n{use}", 11);
            Test($"record Holder\n    F : {type}\n\nvar h = new Holder ()\nh.F = {value}\nlet v = h.F\n{use}", 11);
            Test($"var d = new Dictionary<int, {type}> ()\nd[1] = {value}\nlet v = d[1]\n{use}", 11);
        }

        [Test]
        public void LambdaInContainerErrors()
        {
            TestError("let fs = new [x -> x + 1]", CompilerMessages.LambdaArgTypeUnknown);
            TestError("let fs: object = new [x -> x + 1]\nfs", CompilerMessages.LambdaArgTypeUnknown);
            TestError("let fs: Func<int, int>[] = new [(x y) -> x + y]\nfs", CompilerMessages.LambdaArgumentsCountMismatch);
            TestError("let fs: Func<int, int>[] = new [x -> true]\nfs", CompilerMessages.IdentifierTypeMismatch);
        }

        #endregion
    }
}
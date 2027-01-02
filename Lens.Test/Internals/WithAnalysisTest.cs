using System.Linq;
using Lens.Analysis;
using Lens.LanguageServer.Core;
using Lens.SyntaxTree;
using NUnit.Framework;

namespace Lens.Test.Internals
{
    /// <summary>
    /// What an editor is told about a 'with' block: the names it brings into scope, and what each
    /// of them is once it has been written.
    ///
    /// A member named inside a block is spelled exactly like a variable, so none of this can be
    /// read off the text - it all comes from binding.
    /// </summary>
    [TestFixture]
    internal class WithAnalysisTest
    {
        #region Helpers

        private const string Uri = "file:///c:/scripts/test.lns";

        private static ScriptAnalysis Analyze(string source)
        {
            return new ScriptAnalyzer().Analyze(source);
        }

        private static LexemLocation At(int line, int offset)
        {
            return new LexemLocation {Line = line, Offset = offset};
        }

        private static string[] NamesAt(string source, int line, int offset)
        {
            using (var analysis = Analyze(source))
                return analysis.Complete(At(line, offset)).Select(x => x.Label).ToArray();
        }

        private static TokenKind KindOf(ScriptAnalysis analysis, string text, int line)
        {
            return analysis.Tokens.Single(x => x.Text == text && x.Span.Start.Line == line).Kind;
        }

        private static TokenKind KindAt(ScriptAnalysis analysis, int line, int offset)
        {
            return analysis.Tokens.Single(x => x.Span.Start.Line == line && x.Span.Start.Offset == offset).Kind;
        }

        #endregion

        #region Completion

        [Test]
        public void MembersOfAValueAreOffered()
        {
            var names = NamesAt("let sb = new System.Text.StringBuilder ()\nwith sb do\n    Append \"a\"", 3, 5);

            CollectionAssert.Contains(names, "Append");
            CollectionAssert.Contains(names, "Length");
            CollectionAssert.Contains(names, "sb");
        }

        [Test]
        public void MembersAreOfferedInAGetBlock()
        {
            var names = NamesAt("let sb = new System.Text.StringBuilder ()\nwith sb get Length", 2, 13);

            CollectionAssert.Contains(names, "Length");
            CollectionAssert.Contains(names, "Capacity");
        }

        [Test]
        public void StaticMembersOfATypeAreOffered()
        {
            var names = NamesAt("with type Math get Max 1 2", 1, 20);

            CollectionAssert.Contains(names, "Max");
            CollectionAssert.Contains(names, "Abs");
            CollectionAssert.Contains(names, "PI");
        }

        [Test]
        public void InstanceMembersOfATypeAreNotOffered()
        {
            var names = NamesAt("with type string get Concat \"a\" \"b\"", 1, 22);

            CollectionAssert.Contains(names, "Concat");
            CollectionAssert.DoesNotContain(names, "Length");
            CollectionAssert.DoesNotContain(names, "Substring");
        }

        [Test]
        public void StaticMembersOfAValueAreNotOffered()
        {
            var names = NamesAt("with \"abc\" get Length", 1, 16);

            CollectionAssert.Contains(names, "Length");
            CollectionAssert.DoesNotContain(names, "Concat");
        }

        [Test]
        public void EnumMembersAreOffered()
        {
            var names = NamesAt("with type DayOfWeek get Monday", 1, 25);

            CollectionAssert.Contains(names, "Monday");
            CollectionAssert.Contains(names, "Friday");
        }

        [Test]
        public void RecordFieldsAreOffered()
        {
            var names = NamesAt("record Point\n    X : int\n    Y : int\n\nlet p = new Point 1 2\nwith p get X + Y", 6, 12);

            CollectionAssert.Contains(names, "X");
            CollectionAssert.Contains(names, "Y");
            CollectionAssert.Contains(names, "p");
        }

        [Test]
        public void ExtensionMethodsAreNotOffered()
        {
            var source = "use System.Linq\nlet xs = new List<int> ()\nwith xs do\n    Add 1\nxs.Count ()";

            var inside = NamesAt(source, 4, 5);
            CollectionAssert.Contains(inside, "Add");
            CollectionAssert.Contains(inside, "Count");
            CollectionAssert.DoesNotContain(inside, "Select");
            CollectionAssert.DoesNotContain(inside, "Where");

            // the same list after a dot does offer them: only the bare name leaves them out
            using (var analysis = Analyze(source))
                CollectionAssert.Contains(analysis.Complete(At(5, 4)).Select(x => x.Label).ToArray(), "Select");
        }

        [Test]
        public void NestedBlocksOfferTheMembersOfEach()
        {
            var source = "let sb = new System.Text.StringBuilder ()\nwith type Math get\n    with sb get\n        Length";
            var names = NamesAt(source, 4, 9);

            CollectionAssert.Contains(names, "Length");
            CollectionAssert.Contains(names, "Append");
            CollectionAssert.Contains(names, "Max");
            CollectionAssert.Contains(names, "PI");
        }

        [Test]
        public void AnOuterBlockDoesNotOfferTheInnerMembers()
        {
            var source = "let sb = new System.Text.StringBuilder ()\nwith type Math do\n    with sb do\n        Append \"a\"\n    Max 1 2";
            var names = NamesAt(source, 5, 5);

            CollectionAssert.Contains(names, "Max");
            CollectionAssert.DoesNotContain(names, "Append");
        }

        [Test]
        public void ANameIsOfferedOnceAndAsWhatItWouldMean()
        {
            // a variable of the block shadows the member, which shadows the variable outside
            var source = "let Capacity = 1\nwith \"abc\" get\n    let Length = 5\n    Length";

            using (var analysis = Analyze(source))
            {
                var entries = analysis.Complete(At(4, 5));

                Assert.AreEqual(SymbolKind.Local, entries.Single(x => x.Label == "Length").Kind);
                Assert.AreEqual(1, entries.Count(x => x.Label == "Capacity"));
            }
        }

        [Test]
        public void AMemberComesBeforeTheOuterNameItShadows()
        {
            using (var analysis = Analyze("let Length = 1\nwith \"abc\" get Length"))
            {
                var entry = analysis.Complete(At(2, 16)).Single(x => x.Label == "Length");
                Assert.AreNotEqual(SymbolKind.Local, entry.Kind);
            }
        }

        [Test]
        public void MembersAreNotOfferedOutsideTheBlock()
        {
            var source = "let sb = new System.Text.StringBuilder ()\nwith sb do\n    Append \"a\"\nsb";
            var names = NamesAt(source, 4, 1);

            CollectionAssert.Contains(names, "sb");
            CollectionAssert.DoesNotContain(names, "Append");
        }

        [Test]
        public void MembersAreNotOfferedInTheArgument()
        {
            var source = "let sb = new System.Text.StringBuilder ()\nwith sb do\n    Append \"a\"";
            var names = NamesAt(source, 2, 6);

            CollectionAssert.Contains(names, "sb");
            CollectionAssert.DoesNotContain(names, "Append");
        }

        [Test]
        public void MembersAreOfferedInABlockThatIsStillEmpty()
        {
            var names = NamesAt("let sb = new System.Text.StringBuilder ()\nwith sb do\n    ", 3, 5);

            CollectionAssert.Contains(names, "Append");
            CollectionAssert.Contains(names, "sb");
        }

        [Test]
        public void MembersAreOfferedRightAfterGet()
        {
            var names = NamesAt("let sb = new System.Text.StringBuilder ()\nlet n = with sb get ", 2, 21);

            CollectionAssert.Contains(names, "Length");
        }

        [Test]
        public void MembersAreOfferedRightAfterDo()
        {
            var names = NamesAt("with type Math do ", 1, 19);

            CollectionAssert.Contains(names, "Max");
        }

        [Test]
        public void MembersAreOfferedOnANewLineOfABlock()
        {
            var names = NamesAt("let sb = new System.Text.StringBuilder ()\nwith sb do\n    Append \"a\"\n    \nsb", 4, 5);

            CollectionAssert.Contains(names, "Append");
        }

        [Test]
        public void MembersAreOfferedInAHalfWrittenStatement()
        {
            var names = NamesAt("let sb = new System.Text.StringBuilder ()\nwith sb do\n    Capacity = ", 3, 16);

            CollectionAssert.Contains(names, "Length");
        }

        [Test]
        public void MembersAreOfferedAfterADotAsUsual()
        {
            var names = NamesAt("let sb = new System.Text.StringBuilder ()\nwith sb get Length.ToString ()", 2, 20);

            CollectionAssert.Contains(names, "ToString");
            CollectionAssert.Contains(names, "CompareTo");
            CollectionAssert.DoesNotContain(names, "Append");
        }

        [Test]
        public void MembersOfTheArgumentAreOfferedAfterADot()
        {
            var names = NamesAt("record Foo\n    X: int\n    Y: string\n\nlet a = new Foo 1 \"test\"\nwith a.", 6, 8);

            CollectionAssert.AreEquivalent(new[] {"X", "Y"}, names.Where(x => x == "X" || x == "Y" || x == "a" || x == "Foo").ToArray());
        }

        [Test]
        [TestCase("let s = \"abc\"\nwith s.", 2, 8)]
        [TestCase("let s = \"abc\"\nwith s.Le", 2, 10)]
        [TestCase("let s = \"abc\"\nlet n = with s.", 2, 16)]
        [TestCase("let s = \"abc\"\nwith s.Trim ().", 2, 16)]
        [TestCase("let s = \"abc\"\nwith s. do\n    ()", 2, 8)]
        [TestCase("let s = \"abc\"\nwith s. get Length", 2, 8)]
        [TestCase("let s = \"abc\"\nwith 1 do\n    with s.", 3, 12)]
        [TestCase("let s = \"abc\"\nif true then\n    with s.", 3, 12)]
        public void MembersOfAnUnfinishedArgumentAreOffered(string source, int line, int offset)
        {
            var names = NamesAt(source, line, offset);

            CollectionAssert.Contains(names, "Length");
            CollectionAssert.Contains(names, "Substring");
            CollectionAssert.DoesNotContain(names, "s");
        }

        [Test]
        public void MembersOfAnArgumentInsideABlockComeFromTheBlock()
        {
            // the argument of the inner block is a member of what the outer one was opened on
            var names = NamesAt("let sb = new System.Text.StringBuilder ()\nwith sb do\n    with Length.", 3, 17);

            CollectionAssert.Contains(names, "CompareTo");
            CollectionAssert.DoesNotContain(names, "Append");
        }

        [Test]
        public void TypesAndNamespacesAreOfferedAfterWithType()
        {
            var names = NamesAt("record Point\n    X : int\n\nlet local = 1\nwith type ", 5, 11);

            CollectionAssert.Contains(names, "System");
            CollectionAssert.Contains(names, "Math");
            CollectionAssert.Contains(names, "Point");
            CollectionAssert.Contains(names, "string");
            CollectionAssert.DoesNotContain(names, "local");
        }

        [Test]
        public void TypesAndNamespacesAreOfferedUnderANamespace()
        {
            using (var analysis = Analyze("with type System."))
            {
                var entries = analysis.Complete(At(1, 18));
                var names = entries.Select(x => x.Label).ToArray();

                CollectionAssert.Contains(names, "Text");
                CollectionAssert.Contains(names, "Math");
                CollectionAssert.Contains(names, "DayOfWeek");
                CollectionAssert.Contains(names, "Console");
                CollectionAssert.DoesNotContain(names, "print");

                Assert.AreEqual(SymbolKind.Namespace, entries.First(x => x.Label == "Text").Kind);
                Assert.AreEqual(SymbolKind.HostType, entries.First(x => x.Label == "Math").Kind);
            }
        }

        [Test]
        [TestCase("with type System.Text.", 1, 23, "StringBuilder")]
        [TestCase("with type System.Text.Str", 1, 26, "StringBuilder")]
        [TestCase("let x = with type System.", 1, 26, "Math")]
        [TestCase("with type System. get PI", 1, 18, "Math")]
        [TestCase("with 1 do\n    with type System.IO.", 2, 25, "Path")]
        public void TypesAreOfferedWhereverAWithTypeIsWritten(string source, int line, int offset, string expected)
        {
            CollectionAssert.Contains(NamesAt(source, line, offset), expected);
        }

        [Test]
        public void NewStillLeavesOutWhatCannotBeConstructed()
        {
            // a block is opened on exactly these, which is why its list is not the one 'new' gets
            CollectionAssert.DoesNotContain(NamesAt("new System.", 1, 12), "Math");
            CollectionAssert.DoesNotContain(NamesAt("new System.", 1, 12), "DayOfWeek");
        }

        [Test]
        public void StaticMembersAreStillOfferedAfterTheColons()
        {
            var names = NamesAt("with type Math get Math::", 1, 26);

            CollectionAssert.Contains(names, "Max");
        }

        [Test]
        [TestCase("let a = 1\nwith a ", 2, 8)]
        [TestCase("let a = 1\nwith a g", 2, 9)]
        [TestCase("let a = 1\nlet n = with a ", 2, 16)]
        [TestCase("let a = 1\nwith a.ToString () ", 2, 20)]
        [TestCase("with type Math ", 1, 16)]
        [TestCase("with type System.Math g", 1, 24)]
        [TestCase("with \"do get\" ", 1, 15)]
        [TestCase("with 1 do\n    with 2 ", 2, 12)]
        [TestCase("with 1 do with 2 ", 1, 18)]
        public void GetIsOfferedWhereTheArgumentMayEnd(string source, int line, int offset)
        {
            using (var analysis = Analyze(source))
            {
                var entries = analysis.Complete(At(line, offset));

                Assert.AreEqual(SymbolKind.Keyword, entries.Single(x => x.Label == "get").Kind);
                Assert.AreEqual(SymbolKind.Keyword, entries.Single(x => x.Label == "do").Kind);
            }
        }

        [Test]
        [TestCase("let a = 1\na ", 2, 3)]
        [TestCase("let a = 1\nwith ", 2, 6)]
        [TestCase("let a = 1\nwith a", 2, 7)]
        [TestCase("let a = 1\nwith a do ", 2, 11)]
        [TestCase("let a = 1\nwith a get ", 2, 12)]
        [TestCase("let a = 1\nwith a do\n    ", 3, 5)]
        [TestCase("let a = 1\nwhile a > 0 ", 2, 13)]
        [TestCase("let a = 1\nmatch a with ", 2, 14)]
        public void GetIsNotOfferedElsewhere(string source, int line, int offset)
        {
            CollectionAssert.DoesNotContain(NamesAt(source, line, offset), "get");
        }

        [Test]
        public void AVariableCalledGetIsStillOfferedAsOne()
        {
            using (var analysis = Analyze("let get = 1\nlet a = 2\nwith a "))
                Assert.AreEqual(SymbolKind.Local, analysis.Complete(At(3, 8)).Single(x => x.Label == "get").Kind);
        }

        [Test]
        public void ABrokenFileWithoutABlockOffersNoMembers()
        {
            var names = NamesAt("let sb = new System.Text.StringBuilder ()\nwith sb do\n    Append \"a\"\nvar = = =\n", 5, 1);

            CollectionAssert.Contains(names, "sb");
            CollectionAssert.DoesNotContain(names, "Append");
        }

        #endregion

        #region Hover

        [Test]
        public void APropertyIsDescribed()
        {
            using (var analysis = Analyze("let sb = new System.Text.StringBuilder ()\nwith sb get Length"))
                Assert.AreEqual("StringBuilder.Length : int", analysis.DescribeAt(At(2, 13)));
        }

        [Test]
        public void AnAssignedPropertyIsDescribed()
        {
            using (var analysis = Analyze("let sb = new System.Text.StringBuilder ()\nwith sb do\n    Capacity = 100"))
                Assert.AreEqual("StringBuilder.Capacity : int", analysis.DescribeAt(At(3, 6)));
        }

        [Test]
        public void ACompoundAssignedPropertyIsDescribed()
        {
            using (var analysis = Analyze("let sb = new System.Text.StringBuilder ()\nwith sb do\n    Capacity += 100"))
                Assert.AreEqual("StringBuilder.Capacity : int", analysis.DescribeAt(At(3, 6)));
        }

        [Test]
        public void AMethodIsDescribedWithItsOverloads()
        {
            using (var analysis = Analyze("with \"hello\" get Substring 1"))
            {
                var detail = analysis.DescribeAt(At(1, 19));

                StringAssert.Contains("Substring:string (startIndex:int)", detail);
                StringAssert.Contains("Substring:string (startIndex:int length:int)", detail);
            }
        }

        [Test]
        public void AStaticMemberIsDescribed()
        {
            using (var analysis = Analyze("with type Math get PI"))
                Assert.AreEqual("Math.PI : double", analysis.DescribeAt(At(1, 20)));
        }

        [Test]
        public void AStaticMethodIsDescribed()
        {
            using (var analysis = Analyze("with type Math get Sqrt 4.0"))
                StringAssert.Contains("Sqrt:double (d:double)", analysis.DescribeAt(At(1, 21)));
        }

        [Test]
        public void AnEnumMemberIsDescribed()
        {
            using (var analysis = Analyze("with type DayOfWeek get Monday"))
                StringAssert.Contains("Monday", analysis.DescribeAt(At(1, 26)));
        }

        [Test]
        public void ARecordFieldIsDescribed()
        {
            using (var analysis = Analyze("record Point\n    X : int\n    Y : int\n\nlet p = new Point 1 2\nwith p get X + Y"))
            {
                // the same thing the declaration and a dotted access say
                Assert.AreEqual(analysis.DescribeAt(At(2, 5)), analysis.DescribeAt(At(6, 12)));
                StringAssert.Contains("X", analysis.DescribeAt(At(6, 12)));
                StringAssert.Contains("int", analysis.DescribeAt(At(6, 12)));
            }
        }

        [Test]
        public void TheMemberIsDescribedRatherThanTheNameItShadows()
        {
            using (var analysis = Analyze("let Length = \"outer\"\nwith \"abc\" get Length"))
                Assert.AreEqual("string.Length : int", analysis.DescribeAt(At(2, 17)));
        }

        [Test]
        public void AVariableOfTheBlockIsDescribedAsOne()
        {
            using (var analysis = Analyze("with \"abc\" get\n    let Length = true\n    Length"))
                Assert.AreEqual("let Length : bool", analysis.DescribeAt(At(3, 6)));
        }

        [Test]
        public void AnOuterVariableIsDescribedAsOne()
        {
            using (var analysis = Analyze("let bonus = 5\nwith \"abc\" get Length + bonus"))
                Assert.AreEqual("let bonus : int", analysis.DescribeAt(At(2, 26)));
        }

        [Test]
        public void TheInnermostBlockAnswers()
        {
            using (var analysis = Analyze("let xs = new [1; 2]\nwith \"abc\" get\n    with xs get Length"))
                StringAssert.StartsWith("int[]", analysis.DescribeAt(At(3, 18)));
        }

        #endregion

        #region Definitions and references

        private const string RecordSource = "record Point\n    X : int\n    Y : int\n\nlet p = new Point 1 2\nlet sum = with p get X + Y\nwith p do\n    X = 10\n    Y += 1\np.X";

        [Test]
        public void ARecordFieldLeadsToItsDeclaration()
        {
            using (var analysis = Analyze(RecordSource))
            {
                var symbol = analysis.FindSymbol(At(6, 22));

                Assert.IsNotNull(symbol);
                Assert.AreEqual("X", symbol.Name);
                Assert.AreEqual(SymbolKind.RecordField, symbol.Kind);
                Assert.AreEqual(2, symbol.Declaration.Value.Start.Line);
                Assert.AreEqual(5, symbol.Declaration.Value.Start.Offset);
                Assert.IsTrue(symbol.CanRename);
            }
        }

        [Test]
        public void AnAssignedRecordFieldLeadsToItsDeclaration()
        {
            using (var analysis = Analyze(RecordSource))
            {
                var plain = analysis.FindSymbol(At(8, 5));
                var compound = analysis.FindSymbol(At(9, 5));

                Assert.AreEqual(2, plain.Declaration.Value.Start.Line);
                Assert.AreEqual(3, compound.Declaration.Value.Start.Line);
                Assert.AreEqual("Y", compound.Name);
            }
        }

        [Test]
        public void ReferencesOfARecordFieldIncludeTheBareOnes()
        {
            using (var analysis = Analyze(RecordSource))
            {
                var atDeclaration = analysis.FindSymbol(At(2, 5));
                var lines = atDeclaration.References.Select(x => x.Start.Line).OrderBy(x => x).ToArray();

                // the declaration, the read, the assignment and the dotted access
                CollectionAssert.AreEqual(new[] {2, 6, 8, 10}, lines);

                var atUse = analysis.FindSymbol(At(8, 5));
                CollectionAssert.AreEquivalent(atDeclaration.References, atUse.References);
            }
        }

        [Test]
        public void EachReferenceCoversTheNameOnly()
        {
            using (var analysis = Analyze(RecordSource))
            {
                var symbol = analysis.FindSymbol(At(3, 5));

                foreach (var curr in symbol.References)
                {
                    Assert.AreEqual(curr.Start.Line, curr.End.Line);
                    Assert.AreEqual(1, curr.End.Offset - curr.Start.Offset, curr.ToString());
                }
            }
        }

        [Test]
        public void AHostMemberHasNoDeclaration()
        {
            using (var analysis = Analyze("let sb = new System.Text.StringBuilder ()\nwith sb get Length"))
            {
                var symbol = analysis.FindSymbol(At(2, 13));

                Assert.IsNotNull(symbol);
                Assert.AreEqual("Length", symbol.Name);
                Assert.AreEqual(SymbolKind.Member, symbol.Kind);
                Assert.IsNull(symbol.Declaration);
                Assert.IsFalse(symbol.CanRename);
            }
        }

        [Test]
        public void AMemberIsNotAReferenceToTheVariableItShadows()
        {
            using (var analysis = Analyze("let Length = 1\nlet n = with \"abc\" get Length\nLength"))
            {
                var variable = analysis.FindSymbol(At(1, 5));

                Assert.AreEqual(SymbolKind.Local, variable.Kind);
                CollectionAssert.AreEqual(new[] {1, 3}, variable.References.Select(x => x.Start.Line).OrderBy(x => x).ToArray());

                Assert.AreEqual(SymbolKind.Member, analysis.FindSymbol(At(2, 24)).Kind);
            }
        }

        [Test]
        public void AMemberIsNotAReferenceToTheFunctionItShadows()
        {
            using (var analysis = Analyze("fun Trim:string -> \"x\"\nlet a = with \" abc \" get Trim ()\nTrim ()"))
            {
                var function = analysis.FindSymbol(At(1, 5));

                Assert.AreEqual(SymbolKind.Function, function.Kind);
                CollectionAssert.AreEqual(new[] {1, 3}, function.References.Select(x => x.Start.Line).OrderBy(x => x).ToArray());

                Assert.AreEqual(SymbolKind.Member, analysis.FindSymbol(At(2, 26)).Kind);
                Assert.AreEqual(SymbolKind.Function, analysis.FindSymbol(At(3, 1)).Kind);
            }
        }

        [Test]
        public void AVariableUsedInsideABlockLeadsToItsDeclaration()
        {
            using (var analysis = Analyze("let bonus = 5\nlet sb = new System.Text.StringBuilder ()\nwith sb do\n    Capacity = bonus"))
            {
                var symbol = analysis.FindSymbol(At(4, 16));

                Assert.AreEqual(SymbolKind.Local, symbol.Kind);
                Assert.AreEqual(1, symbol.Declaration.Value.Start.Line);
                Assert.AreEqual(2, symbol.References.Count);
            }
        }

        [Test]
        public void TheArgumentLeadsToItsDeclaration()
        {
            using (var analysis = Analyze("let sb = new System.Text.StringBuilder ()\nwith sb do\n    Capacity = 10"))
            {
                var symbol = analysis.FindSymbol(At(2, 6));

                Assert.AreEqual(SymbolKind.Local, symbol.Kind);
                Assert.AreEqual(1, symbol.Declaration.Value.Start.Line);
            }
        }

        [Test]
        public void TheTypeOfATypeBlockLeadsToItsDeclaration()
        {
            using (var analysis = Analyze("record Point\n    X : int\n\nwith type Point do\n    ()"))
            {
                var symbol = analysis.FindSymbol(At(4, 11));

                Assert.IsNotNull(symbol);
                Assert.AreEqual(SymbolKind.Record, symbol.Kind);
                Assert.AreEqual(1, symbol.Declaration.Value.Start.Line);
            }
        }

        [Test]
        public void KeywordsOfTheExpressionAreNotSymbols()
        {
            using (var analysis = Analyze("let get = 1\nlet n = with \"abc\" get Length\nget"))
            {
                // 'get' the keyword is not a mention of 'get' the variable
                var variable = analysis.FindSymbol(At(1, 5));
                CollectionAssert.AreEqual(new[] {1, 3}, variable.References.Select(x => x.Start.Line).OrderBy(x => x).ToArray());
            }
        }

        #endregion

        #region Rename

        [Test]
        public void RenamingARecordFieldFromInsideABlockEditsEveryMention()
        {
            using (var service = new LensLanguageService())
            {
                service.Open(Uri, RecordSource);

                var outcome = service.Rename(Uri, new TextPosition(7, 4), "Left");

                Assert.IsTrue(outcome.IsAllowed, outcome.Refusal);
                Assert.AreEqual(4, outcome.Edits.Count);
                Assert.IsTrue(outcome.Edits.All(x => x.Text == "Left"));
            }
        }

        [Test]
        public void RenamingARecordFieldAtItsDeclarationEditsTheBareMentions()
        {
            using (var service = new LensLanguageService())
            {
                service.Open(Uri, RecordSource);

                var outcome = service.Rename(Uri, new TextPosition(2, 4), "Top");

                Assert.IsTrue(outcome.IsAllowed, outcome.Refusal);
                CollectionAssert.AreEquivalent(new[] {2, 5, 8}, outcome.Edits.Select(x => x.Range.Start.Line).ToArray());
            }
        }

        [Test]
        public void RenamingAHostMemberIsRefused()
        {
            using (var service = new LensLanguageService())
            {
                service.Open(Uri, "let sb = new System.Text.StringBuilder ()\nwith sb get Length");

                var outcome = service.Rename(Uri, new TextPosition(1, 13), "Size");

                Assert.IsFalse(outcome.IsAllowed);
                Assert.IsNotEmpty(outcome.Refusal);
            }
        }

        [Test]
        public void RenamingAVariableLeavesTheMemberItIsShadowedByAlone()
        {
            using (var service = new LensLanguageService())
            {
                service.Open(Uri, "let Length = 1\nlet n = with \"abc\" get Length\nLength");

                var outcome = service.Rename(Uri, new TextPosition(0, 4), "size");

                Assert.IsTrue(outcome.IsAllowed, outcome.Refusal);
                CollectionAssert.AreEquivalent(new[] {0, 2}, outcome.Edits.Select(x => x.Range.Start.Line).ToArray());
            }
        }

        #endregion

        #region Colouring

        [Test]
        public void WordsOfTheExpressionAreKeywords()
        {
            using (var analysis = Analyze("let sb = new System.Text.StringBuilder ()\nlet n = with sb get Length\nwith type Math do\n    Max 1 2"))
            {
                // with .. get
                Assert.AreEqual(TokenKind.Keyword, KindAt(analysis, 2, 9));
                Assert.AreEqual(TokenKind.Keyword, KindAt(analysis, 2, 17));

                // with type .. do
                Assert.AreEqual(TokenKind.Keyword, KindAt(analysis, 3, 1));
                Assert.AreEqual(TokenKind.Keyword, KindAt(analysis, 3, 6));
                Assert.AreEqual(TokenKind.Keyword, KindAt(analysis, 3, 16));
            }
        }

        [Test]
        public void GetIsAKeywordBeforeABlockOnTheNextLine()
        {
            using (var analysis = Analyze("let n = with \"abc\" get\n    Length"))
                Assert.AreEqual(TokenKind.Keyword, KindOf(analysis, "get", 1));
        }

        [Test]
        public void GetIsAnOrdinaryNameElsewhere()
        {
            using (var analysis = Analyze("let get = 1\nlet n = with \"abc\" get Length + get"))
            {
                Assert.AreNotEqual(TokenKind.Keyword, KindOf(analysis, "get", 1));

                var onSecondLine = analysis.Tokens.Where(x => x.Text == "get" && x.Span.Start.Line == 2).OrderBy(x => x.Span.Start.Offset).ToArray();
                Assert.AreEqual(2, onSecondLine.Length);
                Assert.AreEqual(TokenKind.Keyword, onSecondLine[0].Kind);
                Assert.AreNotEqual(TokenKind.Keyword, onSecondLine[1].Kind);
            }
        }

        [Test]
        public void MembersAreColouredByWhatTheyAre()
        {
            using (var analysis = Analyze("let sb = new System.Text.StringBuilder ()\nwith sb do\n    Capacity = 10\n    Append \"a\"\n    Length += 0"))
            {
                Assert.AreEqual(TokenKind.Field, KindOf(analysis, "Capacity", 3));
                Assert.AreEqual(TokenKind.Function, KindOf(analysis, "Append", 4));
                Assert.AreEqual(TokenKind.Field, KindOf(analysis, "Length", 5));
            }
        }

        [Test]
        public void AMemberIsNotColouredAsTheFunctionItShadows()
        {
            using (var analysis = Analyze("fun Length:int -> 1\nlet n = with \"abc\" get Length\nLength ()"))
            {
                Assert.AreEqual(TokenKind.Field, KindOf(analysis, "Length", 2));
                Assert.AreEqual(TokenKind.Function, KindOf(analysis, "Length", 3));
            }
        }

        [Test]
        public void VariablesInsideABlockKeepTheirColour()
        {
            using (var analysis = Analyze("let bonus = 1\nlet n = with \"abc\" get Length + bonus"))
                Assert.AreEqual(KindOf(analysis, "bonus", 1), KindOf(analysis, "bonus", 2));
        }

        #endregion

        #region Diagnostics

        [Test]
        public void ACleanBlockReportsNothing()
        {
            using (var analysis = Analyze("let sb = with new System.Text.StringBuilder () do\n    Capacity = 10\n    Append \"a\"\nlet n = with sb get Length\nwith type Math get Max n 2"))
            {
                Assert.IsEmpty(analysis.Diagnostics.Select(x => x.Message).ToArray());
                Assert.IsFalse(analysis.HasSyntaxErrors);
            }
        }

        [Test]
        public void AnUnknownNameIsReportedWhereItIs()
        {
            using (var analysis = Analyze("let sb = new System.Text.StringBuilder ()\nwith sb get Nonexistent"))
            {
                var problem = analysis.Diagnostics.Single();

                StringAssert.StartsWith("LE3", problem.Message);
                StringAssert.Contains("Nonexistent", problem.Message);
                Assert.AreEqual(2, problem.Span.Start.Line);
                Assert.AreEqual(13, problem.Span.Start.Offset);
                Assert.AreEqual(24, problem.Span.End.Offset);
            }
        }

        [Test]
        public void EveryBrokenStatementOfABlockIsReported()
        {
            using (var analysis = Analyze("let sb = new System.Text.StringBuilder ()\nwith sb do\n    Capacity = \"a\"\n    Append \"ok\"\n    Nonexistent = 1\n    Insert true"))
            {
                CollectionAssert.AreEqual(new[] {3, 5, 6}, analysis.Diagnostics.Select(x => x.Span.Start.Line).OrderBy(x => x).ToArray());
            }
        }

        [Test]
        public void AMistakeInsideABlockDoesNotHideTheOnesAfterIt()
        {
            using (var analysis = Analyze("let sb = new System.Text.StringBuilder ()\nwith sb do\n    Nonexistent = 1\nlet x : int = \"a\""))
            {
                CollectionAssert.AreEqual(new[] {3, 4}, analysis.Diagnostics.Select(x => x.Span.Start.Line).OrderBy(x => x).ToArray());
            }
        }

        [Test]
        public void AnUnknownTypeIsReported()
        {
            using (var analysis = Analyze("with type Nonexistent get 1"))
            {
                var problem = analysis.Diagnostics.Single();

                StringAssert.Contains("Nonexistent", problem.Message);
                Assert.AreEqual(1, problem.Span.Start.Line);
            }
        }

        [Test]
        public void AnArgumentWithoutAValueIsReported()
        {
            using (var analysis = Analyze("with null get ToString ()"))
                StringAssert.StartsWith("LE3", analysis.Diagnostics.First().Message);
        }

        [Test]
        public void AMissingKeywordIsASyntaxError()
        {
            using (var analysis = Analyze("let x = 1\nwith x"))
            {
                Assert.IsTrue(analysis.HasSyntaxErrors);
                StringAssert.StartsWith("LE2092", analysis.Diagnostics.First().Message);
            }
        }

        [Test]
        public void AMissingBlockIsASyntaxError()
        {
            using (var analysis = Analyze("let x = 1\nwith x do"))
            {
                Assert.IsTrue(analysis.HasSyntaxErrors);
                StringAssert.StartsWith("LE2093", analysis.Diagnostics.First().Message);
            }
        }

        [Test]
        public void NothingAboutAHalfWrittenBlockThrows()
        {
            foreach (var source in new[] {"with", "with ", "with type", "with type Math", "with type Math get", "with x do\n    ", "with 1 get get", "with with 1 get 2 get 3"})
            {
                using (var analysis = Analyze(source))
                {
                    Assert.DoesNotThrow(() => { var _ = analysis.Diagnostics; }, source);
                    Assert.DoesNotThrow(() => { var _ = analysis.Tokens; }, source);
                    Assert.DoesNotThrow(() => analysis.Complete(At(1, source.Split('\n')[0].Length + 1)), source);
                    Assert.DoesNotThrow(() => analysis.FindSymbol(At(1, 1)), source);
                    Assert.DoesNotThrow(() => analysis.DescribeAt(At(1, 6)), source);
                }
            }
        }

        #endregion
    }
}

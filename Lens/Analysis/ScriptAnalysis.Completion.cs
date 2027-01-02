using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Lens.Compiler;
using Lens.Lexer;
using Lens.Resolver;
using Lens.SyntaxTree;
using Lens.SyntaxTree.ControlFlow;

namespace Lens.Analysis
{
    /// <summary>
    /// What may be written at a point in the file.
    ///
    /// Two questions, not one. After a '.' the answer is the members of whatever is to the left,
    /// which needs the receiver's bound type. Anywhere else it is every name in scope, which needs
    /// the scope chain. The first is the harder one, because 'foo.' does not parse: the text is
    /// analysed a second time with the dot and the partial name blanked out, so that 'foo' is a
    /// complete expression again and binding can say what it is.
    /// </summary>
    public sealed partial class ScriptAnalysis
    {
        #region Completion

        /// <summary>
        /// The names that may be written at a position.
        /// </summary>
        public IReadOnlyList<CompletionEntry> Complete(LexemLocation position)
        {
            // a 'declare' block holds declarations and nothing else, so the only thing that may be
            // written where one of them begins is the word that says which kind it is
            if (IsCompletingDeclarationKeyword(position))
                return CompleteDeclarationKeywords();

            // an '@' at the start of a line is followed by an attribute, and which ones make sense
            // there depends on the declaration below it
            var attributePrefix = FindAttributePrefix(position, out var targets);
            if (attributePrefix != null)
                return CompleteAttributes(attributePrefix, targets);

            // a 'use' directive names a namespace rather than an expression, and its dots separate
            // namespace segments rather than reaching a member of anything
            var namespacePrefix = FindNamespacePrefix(position);
            if (namespacePrefix != null)
                return CompleteNamespaces(namespacePrefix);

            // 'with type' is followed by a type as well, and any type will do: a static class or
            // an enum is what such a block is most often opened on
            var withTypePrefix = FindWithTypePrefix(position);
            if (withTypePrefix != null)
                return CompleteTypes(withTypePrefix, false);

            var receiver = FindReceiver(position);
            if (receiver != null)
                return CompleteMembers(receiver.Type, receiver.IsStatic);

            // 'new' is followed by a type and by nothing else, so the names in scope are the wrong
            // answer there however many of them there are
            var newPrefix = FindNewPrefix(position);

            return newPrefix == null
                ? CompleteNamedArguments(position).Concat(CompleteNames(position)).ToArray()
                : CompleteTypes(newPrefix);
        }

        /// <summary>
        /// The words that may open an entry of a 'declare' block.
        /// </summary>
        private static IReadOnlyList<CompletionEntry> CompleteDeclarationKeywords()
        {
            return DeclarationKeywords
                   .Select(x => new CompletionEntry(x, SymbolKind.Keyword, "keyword"))
                   .ToArray();
        }

        /// <summary>
        /// The namespaces that may follow what has been typed of a 'use' directive so far.
        /// </summary>
        private IReadOnlyList<CompletionEntry> CompleteNamespaces(string prefix)
        {
            var result = new List<CompletionEntry>();

            foreach (var curr in _context.NamespacesUnder(prefix))
                result.Add(new CompletionEntry(curr, SymbolKind.Namespace, prefix.Length == 0 ? curr : prefix + "." + curr));

            return result;
        }

        /// <summary>
        /// The types that may follow a 'new'.
        ///
        /// Nothing but a type may: the names in scope are all wrong there, and there are enough of
        /// them to bury the one word that would have compiled.
        /// </summary>
        /// <param name="constructibleOnly">
        /// True after a 'new', which can only be followed by something that has a constructor.
        /// </param>
        private IReadOnlyList<CompletionEntry> CompleteTypes(string prefix, bool constructibleOnly = true)
        {
            var result = new List<CompletionEntry>();
            var seen = new HashSet<string>();

            // what the script declares goes first: there is a handful of those against thousands of
            // host types, and a record is what a script constructs most of the time
            if (prefix.Length == 0)
            {
                foreach (var curr in _context.DefinedTypes)
                {
                    if (curr.Key.StartsWith("<") || !seen.Add(curr.Key))
                        continue;

                    result.Add(
                        new CompletionEntry(
                            curr.Key,
                            curr.Value.IsImported ? SymbolKind.HostType : SymbolKind.Record,
                            curr.Value.TypeInfo?.FullName ?? curr.Key
                        )
                    );
                }

                // the language's own names for host types: 'string' is what a script writes, and no
                // namespace leads to it - System holds a 'String'
                foreach (var curr in TypeResolver.Aliases)
                {
                    if (seen.Add(curr.Key))
                        result.Add(new CompletionEntry(curr.Key, SymbolKind.HostType, curr.Value.FullName ?? curr.Key));
                }
            }

            foreach (var curr in prefix.Length == 0 ? _context.TypesInScope() : _context.TypesInNamespace(prefix))
            {
                if (constructibleOnly ? !IsConstructible(curr) : !IsNameable(curr))
                    continue;

                var name = TypeNames.ShortNameOf(curr);
                if (!seen.Add(name))
                    continue;

                result.Add(new CompletionEntry(name, SymbolKind.HostType, TypeNames.SignatureOf(curr)));
            }

            // a type may also be reached by spelling out where it lives, so the namespaces under
            // what has been typed so far belong in the list beside the types themselves
            foreach (var curr in _context.NamespacesUnder(prefix))
            {
                if (seen.Add(curr))
                    result.Add(new CompletionEntry(curr, SymbolKind.Namespace, prefix.Length == 0 ? curr : prefix + "." + curr));
            }

            return result;
        }

        /// <summary>
        /// The attributes that may be written above any of the given targets, without the suffix
        /// that a script may leave out as well.
        /// </summary>
        private IReadOnlyList<CompletionEntry> CompleteAttributes(string prefix, AttributeTargets targets)
        {
            var result = new List<CompletionEntry>();
            var seen = new HashSet<string>();

            // a host may have registered an attribute under a name of its own
            if (prefix.Length == 0)
            {
                foreach (var curr in _context.DefinedTypes)
                {
                    if (!curr.Value.IsImported)
                        continue;

                    var type = curr.Value.TypeInfo.Materialize();
                    if (IsAttributeOffered(type, targets) && seen.Add(curr.Key))
                        result.Add(new CompletionEntry(curr.Key, SymbolKind.HostType, type.FullName));
                }
            }

            foreach (var curr in prefix.Length == 0 ? _context.TypesInScope() : _context.TypesInNamespace(prefix))
            {
                if (curr.IsNested || !IsAttributeOffered(curr, targets))
                    continue;

                var name = curr.Name.Length > AttributeSuffix.Length && curr.Name.EndsWith(AttributeSuffix, StringComparison.Ordinal)
                    ? curr.Name.Substring(0, curr.Name.Length - AttributeSuffix.Length)
                    : curr.Name;

                if (seen.Add(name))
                    result.Add(new CompletionEntry(name, SymbolKind.HostType, curr.FullName));
            }

            foreach (var curr in _context.NamespacesUnder(prefix))
            {
                if (seen.Add(curr))
                    result.Add(new CompletionEntry(curr, SymbolKind.Namespace, prefix.Length == 0 ? curr : prefix + "." + curr));
            }

            return result;
        }

        /// <summary>
        /// The named arguments that may still be added to the attribute the caret is in, together
        /// with the '=' that has to follow. Empty anywhere else.
        /// </summary>
        private IReadOnlyList<CompletionEntry> CompleteNamedArguments(LexemLocation position)
        {
            var result = new List<CompletionEntry>();

            var caret = IndexOf(position);
            if (caret < 0)
                return result;

            var start = caret;
            while (start > 0 && Source[start - 1] != '\n')
                start--;

            var end = caret;
            while (end < Source.Length && Source[end] != '\r' && Source[end] != '\n')
                end++;

            // without the literals, whatever is left that looks like syntax is syntax
            var line = Literal.Replace(Source.Substring(start, end - start), x => new string('"', x.Length));

            var match = AttributeArguments.Match(line.Substring(0, caret - start));
            if (!match.Success || match.Value.Count(x => x == '(') != match.Value.Count(x => x == ')'))
                return result;

            Type type;
            try
            {
                type = _context.FindAttributeType(new TypeSignature(match.Groups["name"].Value), out _, out _)?.Materialize();
            }
            catch (Exception)
            {
                return result;
            }

            if (type == null)
                return result;

            // the one under the caret is being replaced rather than repeated, and has its '=' already
            var word = match.Groups["word"].Index;
            var existing = NamedArgument.Matches(line).Cast<Match>().ToArray();
            var used = new HashSet<string>(existing.Where(x => x.Index != word).Select(x => x.Groups["name"].Value));
            var suffix = existing.Any(x => x.Index == word) ? "" : "=";

            foreach (var curr in Context.AttributeMembersOf(type))
            {
                if (!used.Contains(curr.Key))
                    result.Add(new CompletionEntry(curr.Key + suffix, SymbolKind.Member, TypeNames.Of(curr.Value)));
            }

            return result;
        }

        /// <summary>
        /// The part of an attribute's name that a script does not have to write.
        /// </summary>
        private const string AttributeSuffix = "Attribute";

        /// <summary>
        /// Whether an attribute is worth offering: it compiles above one of the targets.
        /// </summary>
        private static bool IsAttributeOffered(Type type, AttributeTargets targets)
        {
            try
            {
                return Context.IsAttributeApplicable(type, targets) && ObsoleteInfo.Of(type)?.IsError != true;
            }
            catch (Exception)
            {
                // a type that refers to an assembly which is not there cannot be examined, and
                // could not be used either
                return false;
            }
        }

        /// <summary>
        /// Whether 'new' could be written in front of a type. An interface or an abstract class has
        /// no instances, and an enum has all of its own already.
        /// </summary>
        private static bool IsConstructible(Type type)
        {
            return !type.IsAbstract
                   && !type.IsInterface
                   && !type.IsEnum
                   && !type.IsSpecialName
                   && type.Name.IndexOf('<') < 0;
        }

        /// <summary>
        /// Whether a type is one a script could name: not something a compiler generated.
        /// </summary>
        private static bool IsNameable(Type type)
        {
            return !type.IsSpecialName && type.Name.IndexOf('<') < 0;
        }

        /// <summary>
        /// Everything visible at a position: locals in scope, then the environment.
        /// </summary>
        private IReadOnlyList<CompletionEntry> CompleteNames(LexemLocation position)
        {
            var result = new List<CompletionEntry>();
            var seen = new HashSet<string>();

            AddScopedNames(result, seen, position);

            foreach (var curr in _context.DefinedProperties)
            {
                if (seen.Add(curr.Key))
                    result.Add(new CompletionEntry(curr.Key, SymbolKind.GlobalVariable, TypeNames.Of(curr.Value.PropertyType)));
            }

            foreach (var curr in _context.MainType.Methods)
            {
                if (curr.Name.StartsWith("<") || !seen.Add(curr.Name))
                    continue;

                result.Add(new CompletionEntry(curr.Name, SymbolKind.Function, Describe(curr)));
            }

            foreach (var curr in _context.DefinedTypes)
            {
                if (curr.Key.StartsWith("<") || !seen.Add(curr.Key))
                    continue;

                result.Add(new CompletionEntry(curr.Key, SymbolKind.HostType, curr.Value.TypeInfo?.FullName ?? curr.Key));
            }

            // 'get' is a keyword in one place only - where it ends the argument of a 'with' - and
            // is offered there, beside the 'do' that may end it as well
            if (IsEndingWithArgument(position) && seen.Add(WithGetKeyword))
                result.Add(new CompletionEntry(WithGetKeyword, SymbolKind.Keyword, "keyword"));

            foreach (var curr in Keywords)
            {
                if (seen.Add(curr))
                    result.Add(new CompletionEntry(curr, SymbolKind.Keyword, "keyword"));
            }

            return result;
        }

        /// <summary>
        /// The word that makes a 'with' expression return the value of its block.
        /// </summary>
        private const string WithGetKeyword = "get";

        /// <summary>
        /// Whether the caret is where the argument of a 'with' may end: the header is written on
        /// this line, something of its argument precedes the word being typed, and neither 'do'
        /// nor 'get' has been written yet.
        /// </summary>
        private bool IsEndingWithArgument(LexemLocation position)
        {
            var hasArgument = false;
            var found = false;

            foreach (var curr in _lexer.Lexems)
            {
                if (curr.StartLocation.Line != position.Line)
                    continue;

                // the word the caret is in, or against the end of, is the one being typed
                if (curr.EndLocation.Offset >= position.Offset)
                    break;

                switch (curr.Type)
                {
                    case LexemType.With:
                        found = true;
                        hasArgument = false;
                        break;

                    case LexemType.Match:
                        // 'match x with' ends a line with the same word and opens no block
                        return false;

                    case LexemType.Do:
                        found = false;
                        break;

                    case LexemType.Type:
                        // 'with type' has not named its argument yet
                        break;

                    case LexemType.Identifier when curr.Value == WithGetKeyword && hasArgument:
                        found = false;
                        break;

                    default:
                        hasArgument = true;
                        break;
                }
            }

            return found && hasArgument;
        }

        /// <summary>
        /// The names that come from the scopes around a position: the variables declared in them,
        /// and the members of whatever the 'with' blocks among them were opened on.
        ///
        /// A block is most often being typed into when the question is asked, and a block whose
        /// statement is half-written - or not written at all yet - does not parse, which leaves
        /// nothing in the tree to say the caret is inside one. So when the file is broken and a
        /// 'with' stands somewhere above the caret, the file is read a second time with a name
        /// put where the caret is, and that reading answers if it finds a block there.
        /// </summary>
        private void AddScopedNames(List<CompletionEntry> target, HashSet<string> seen, LexemLocation position)
        {
            var patched = HasWithFrameAt(position) ? null : WithPlaceholderAt(position);
            if (patched != null)
            {
                // the placeholder follows the space that sets it apart from whatever precedes it
                var inside = new LexemLocation {Line = position.Line, Offset = position.Offset + 2};

                using (var variant = _analyzer.AnalyzeVariant(patched, _baseDirectory))
                {
                    if (variant.HasWithFrameAt(inside))
                    {
                        variant.AddScopedNamesAt(target, seen, inside);
                        return;
                    }
                }
            }

            AddScopedNamesAt(target, seen, position);
        }

        /// <summary>
        /// The scoped names as this reading of the file sees them, from the innermost scope
        /// outwards - the order in which binding looks a name up, so that what is listed first is
        /// what the name would mean.
        /// </summary>
        private void AddScopedNamesAt(List<CompletionEntry> target, HashSet<string> seen, LexemLocation position)
        {
            foreach (var scope in _context.ScopesAt(position))
            {
                foreach (var local in scope.Locals.Values)
                {
                    if (local.Name.StartsWith("<") || !seen.Add(local.Name))
                        continue;

                    target.Add(
                        new CompletionEntry(
                            local.Name,
                            local.ArgumentId != null ? SymbolKind.Parameter : SymbolKind.Local,
                            TypeName(local.Type)
                        )
                    );
                }

                // the block's own variables shadow the members, and the members everything outside
                var frame = WithFrameAt(scope, position);
                if (frame == null)
                    continue;

                foreach (var member in CompleteMembers(frame.Type, frame.IsStatic, false))
                {
                    if (seen.Add(member.Label))
                        target.Add(member);
                }
            }
        }

        /// <summary>
        /// Whether a position is inside the block of a 'with' expression.
        /// </summary>
        private bool HasWithFrameAt(LexemLocation position)
        {
            return _context.ScopesAt(position).Any(x => WithFrameAt(x, position) != null);
        }

        /// <summary>
        /// The 'with' frame of a scope, if the position is really inside its block.
        ///
        /// A block is recorded as reaching up to whatever follows it, so the start of the next
        /// statement counts as its last position - which is right for a name being typed at the
        /// end of its last line, and wrong for one typed after it at a shallower indent.
        /// </summary>
        private WithFrame WithFrameAt(Scope scope, LexemLocation position)
        {
            if (scope.With == null)
                return null;

            var block = _context.BoundScopes.FirstOrDefault(x => x.Value == scope).Key as CodeBlockNode;
            var first = block?.Statements.FirstOrDefault();

            if (first != null && first.StartLocation.Line != 0 && position.Line > first.StartLocation.Line && position.Offset < first.StartLocation.Offset)
                return null;

            return scope.With;
        }

        /// <summary>
        /// The source with a name written at a position, or null when doing so could not reveal a
        /// 'with' block around it: the file parses as it stands, or has no 'with' above the caret.
        /// </summary>
        private string WithPlaceholderAt(LexemLocation position)
        {
            if (!HasSyntaxErrors)
                return null;

            var caret = IndexOf(position);
            if (caret < 0)
                return null;

            var mentioned = _lexer.Lexems.Any(
                x => x.Type == LexemType.With
                     && (x.StartLocation.Line < position.Line || (x.StartLocation.Line == position.Line && x.StartLocation.Offset < position.Offset))
            );

            return mentioned
                ? Source.Substring(0, caret) + " " + WithPlaceholder + " " + Source.Substring(caret)
                : null;
        }

        /// <summary>
        /// A name no script declares, standing in for the one that is about to be typed.
        /// </summary>
        private const string WithPlaceholder = "__lens_caret__";

        /// <summary>
        /// The members of a type, extension methods included - a LENS script spends most of its
        /// time in LINQ, and an editor that does not offer Select is not offering much.
        /// </summary>
        /// <param name="includeExtensions">
        /// False for the members a 'with' block offers: an extension method is not a member, and a
        /// block does not resolve one by its bare name.
        /// </param>
        private IReadOnlyList<CompletionEntry> CompleteMembers(TypeEntry type, bool isStatic, bool includeExtensions = true)
        {
            var result = new List<CompletionEntry>();
            var seen = new HashSet<string>();

            // by declaration rather than by name: a record's type can arrive here as any of several
            // entries over the same declaration, and only the declaration has members to list. An
            // instantiation of a generic one is not named after its declaration at all - Foo<int>
            // is reached through the entry it was constructed from.
            var declared = _context.DeclarationOf(type);
            if (declared != null && !declared.IsImported)
            {
                if (isStatic)
                    return result;

                foreach (var curr in declared.Fields)
                    if (seen.Add(curr.Name))
                        result.Add(new CompletionEntry(curr.Name, SymbolKind.RecordField, TypeName(_context.MemberTypeOf(type, curr.Type))));

                foreach (var curr in declared.Methods)
                    if (!curr.Name.StartsWith("<") && seen.Add(curr.Name))
                        result.Add(new CompletionEntry(curr.Name, SymbolKind.Member, Describe(curr, type)));

                return result;
            }

            AddReflectedMembers(result, seen, type, isStatic);

            // an extension method is called on a value, never on a type name
            if (!isStatic && includeExtensions)
                AddExtensionMethods(result, seen, type);

            return result;
        }

        /// <summary>
        /// The public surface of a .NET type.
        /// </summary>
        private void AddReflectedMembers(List<CompletionEntry> target, HashSet<string> seen, TypeEntry type, bool isStatic)
        {
            // LENS keeps the two apart: '.' reaches an instance member of a value, '::' a static
            // member of a type, so offering both under either would be offering what will not compile
            var flags = BindingFlags.Public
                        | BindingFlags.FlattenHierarchy
                        | (isStatic ? BindingFlags.Static : BindingFlags.Instance);

            try
            {
                var raw = ReflectableForm(type);
                if (raw == null)
                    return;

                // when the members come off the definition rather than off the instantiation, they
                // are written in terms of its parameters, and the caller asked about List<int>
                var arguments = raw.IsGenericTypeDefinition && !type.IsGenericTypeDefinition
                    ? TypeNames.ArgumentsOf(type)
                    : null;

                foreach (var curr in raw.GetProperties(flags))
                    if (seen.Add(curr.Name))
                        target.Add(new CompletionEntry(curr.Name, SymbolKind.Member, TypeNames.Of(curr.PropertyType, arguments)));

                foreach (var curr in raw.GetFields(flags))
                    if (seen.Add(curr.Name))
                        target.Add(new CompletionEntry(curr.Name, SymbolKind.Member, TypeNames.Of(curr.FieldType, arguments)));

                foreach (var curr in raw.GetMethods(flags))
                {
                    // property accessors and operators are reached by other syntax, not by name
                    if (curr.IsSpecialName || !seen.Add(curr.Name))
                        continue;

                    target.Add(new CompletionEntry(curr.Name, SymbolKind.Member, Describe(curr, arguments)));
                }
            }
            catch (Exception)
            {
                // a type still under construction answers nothing about itself, and an editor
                // offering no members beats one that stops working
            }
        }

        /// <summary>
        /// The CLR type whose members answer for an entry.
        ///
        /// An instantiation that mentions a declaration - List&lt;T&gt; inside a generic function, or
        /// List&lt;SomeRecord&gt; - has no CLR type until the assembly is emitted, and an analysis run
        /// emits nothing. Its definition does, and carries the same members under the same names,
        /// which is what a completion list is made of.
        /// </summary>
        private static Type ReflectableForm(TypeEntry type)
        {
            if (!type.ContainsDeclared)
                return type.Materialize();

            var definition = type.GetGenericDefinition();

            return definition == null || definition.ContainsDeclared
                ? null
                : definition.Materialize();
        }

        /// <summary>
        /// The extension methods in scope for a type.
        /// </summary>
        private void AddExtensionMethods(List<CompletionEntry> target, HashSet<string> seen, TypeEntry type)
        {
            Dictionary<string, List<MethodInfo>> methods;

            try
            {
                methods = _context.ExtensionMethodsOf(type);
            }
            catch (Exception)
            {
                return;
            }

            foreach (var curr in methods)
            {
                if (!seen.Add(curr.Key))
                    continue;

                target.Add(new CompletionEntry(curr.Key, SymbolKind.Member, DescribeExtension(curr.Value[0], type)));
            }
        }

        #endregion

        #region Receiver resolution

        /// <summary>
        /// An indented line on which nothing has been written yet but the word that opens it.
        /// </summary>
        private static readonly Regex StatementStart = new Regex(
            @"^(?<indent>[ \t]+)[A-Za-z_]*$",
            RegexOptions.Compiled
        );

        /// <summary>
        /// Whether the caret is where a 'declare' block expects the word that opens an entry.
        ///
        /// Read off the text like the other two special positions are, and for the same reason: a
        /// half-written entry does not parse, so the block holding it is not in the tree while it
        /// is being typed. What gives it away anyway is the layout - the caret is at the start of
        /// an indented line, and the line enclosing that one is a 'declare'.
        /// </summary>
        private bool IsCompletingDeclarationKeyword(LexemLocation position)
        {
            var caret = IndexOf(position);
            if (caret < 0)
                return false;

            var lineStart = caret;
            while (lineStart > 0 && Source[lineStart - 1] != '\n')
                lineStart--;

            var match = StatementStart.Match(Source.Substring(lineStart, caret - lineStart));

            return match.Success && EnclosingLine(lineStart, match.Groups["indent"].Value.Length) == "declare";
        }

        /// <summary>
        /// The line enclosing an indented line, without its comment, or "" if there is none.
        ///
        /// The enclosing line is the nearest one above that is written further left: the lines in
        /// between are entries of the same block, and a blank line belongs to no block at all.
        /// </summary>
        private string EnclosingLine(int lineStart, int indent)
        {
            var end = lineStart;

            while (end > 0)
            {
                // step back over the line break that ended the line above
                end--;
                if (end > 0 && Source[end - 1] == '\r')
                    end--;

                var start = end;
                while (start > 0 && Source[start - 1] != '\n')
                    start--;

                var line = WithoutComment(Source.Substring(start, end - start));
                end = start;

                if (line.Trim().Length == 0)
                    continue;

                if (line.Length - line.TrimStart(' ', '\t').Length >= indent)
                    continue;

                return line.Trim();
            }

            return "";
        }

        /// <summary>
        /// A line without the comment that may end it.
        /// </summary>
        private static string WithoutComment(string line)
        {
            var index = line.IndexOf("//", StringComparison.Ordinal);
            return index < 0 ? line : line.Substring(0, index);
        }

        /// <summary>
        /// An attribute whose name is still being typed, with the namespace that has been spelled
        /// out split from the rest.
        /// </summary>
        private static readonly Regex AttributeName = new Regex(
            @"^(?<indent>[ \t]*)@[ \t]*(?<prefix>[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*\.)?[A-Za-z0-9_]*$",
            RegexOptions.Compiled
        );

        /// <summary>
        /// An attribute whose name is complete, up to a place where its next argument may begin:
        /// after a space, unless that space follows the '=' of an argument waiting for its value.
        /// </summary>
        private static readonly Regex AttributeArguments = new Regex(
            @"^[ \t]*@[ \t]*(?<name>[A-Za-z_][A-Za-z0-9_.]*)([ \t]|[ \t][^/]*[^=/ \t][ \t])[ \t]*(?<word>[A-Za-z0-9_]*)$",
            RegexOptions.Compiled
        );

        /// <summary>
        /// An argument of an attribute given by name.
        /// </summary>
        private static readonly Regex NamedArgument = new Regex(
            @"\b(?<name>[A-Za-z_][A-Za-z0-9_]*)[ \t]*=",
            RegexOptions.Compiled
        );

        /// <summary>
        /// A string or a character, including one that has not been closed yet.
        /// </summary>
        private static readonly Regex Literal = new Regex(
            @"@""[^""]*(""|$)|""(\\.|[^""\\])*(""|$)|'(\\.|[^'\\])*('|$)",
            RegexOptions.Compiled
        );

        /// <summary>
        /// The namespace the name of an attribute is being written under, "" when the name is
        /// unqualified, or null when the caret is not naming an attribute at all.
        ///
        /// Read off the text like the rest: an attribute that is still being typed does not parse.
        /// </summary>
        private string FindAttributePrefix(LexemLocation position, out AttributeTargets targets)
        {
            targets = default(AttributeTargets);

            var caret = IndexOf(position);
            if (caret < 0)
                return null;

            var start = caret;
            while (start > 0 && Source[start - 1] != '\n')
                start--;

            var match = AttributeName.Match(Source.Substring(start, caret - start));
            if (!match.Success)
                return null;

            targets = AttributeTargetsAt(start, caret, match.Groups["indent"].Value.Length);

            var prefix = match.Groups["prefix"].Value;
            return prefix.Length == 0 ? "" : prefix.Substring(0, prefix.Length - 1);
        }

        /// <summary>
        /// What an attribute on a line is going to be applied to. Everything it could possibly be,
        /// when there is nothing there yet to say.
        /// </summary>
        private AttributeTargets AttributeTargetsAt(int lineStart, int caret, int indent)
        {
            // the block says enough by itself, even before the entry below the attribute is typed:
            // a record has nothing but fields, and a type has nothing but labels, which are classes
            if (indent > 0)
            {
                switch (FirstWordOf(EnclosingLine(lineStart, indent)))
                {
                    case "record":
                        return AttributeTargets.Field;

                    case "type":
                        return AttributeTargets.Class;
                }
            }

            foreach (var line in Source.Substring(caret).Split('\n').Skip(1).Select(x => WithoutComment(x).Trim()))
            {
                // several attributes may stand above one declaration, with blank lines in between
                if (line.Length == 0 || line[0] == '@')
                    continue;

                switch (FirstWordOf(line))
                {
                    case "record":
                    case "type":
                        return AttributeTargets.Class;

                    case "fun":
                    case "pure":
                        return AttributeTargets.Method;
                }

                break;
            }

            return AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Field;
        }

        /// <summary>
        /// The word a line begins with.
        /// </summary>
        private static string FirstWordOf(string line)
        {
            return new string(line.TakeWhile(IsNameChar).ToArray());
        }

        /// <summary>
        /// A 'use' directive, with the namespace it names split into the part that is complete and
        /// the part still being typed.
        /// </summary>
        private static readonly Regex UseDirective = new Regex(
            @"^\s*use\s+(?<prefix>[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*\.)?[A-Za-z0-9_]*$",
            RegexOptions.Compiled
        );

        /// <summary>
        /// The namespace whose children the caret is completing, "" for the roots, or null when the
        /// caret is not in a 'use' directive at all.
        ///
        /// Read off the text rather than off the tree, because there is no tree to read: a directive
        /// that ends in a dot does not parse, and one namespace segment is not a node in any case -
        /// the whole of 'use System.Linq' binds to a single name.
        /// </summary>
        private string FindNamespacePrefix(LexemLocation position)
        {
            var caret = IndexOf(position);
            if (caret < 0)
                return null;

            var start = caret;
            while (start > 0 && Source[start - 1] != '\n')
                start--;

            var match = UseDirective.Match(Source.Substring(start, caret - start));
            if (!match.Success)
                return null;

            // the prefix is captured with the dot that separates it from what is being typed
            var prefix = match.Groups["prefix"].Value;
            return prefix.Length == 0 ? "" : prefix.Substring(0, prefix.Length - 1);
        }

        /// <summary>
        /// A 'new' and the type name being written after it, split into the namespace that has been
        /// spelled out and the part still being typed.
        /// </summary>
        private static readonly Regex NewExpression = new Regex(
            @"(^|[^A-Za-z0-9_])new\s+(?<prefix>[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*\.)?[A-Za-z0-9_]*$",
            RegexOptions.Compiled
        );

        /// <summary>
        /// The namespace the type name after a 'new' is being written under, "" when the name is
        /// unqualified, or null when the caret is not naming a constructed type at all.
        ///
        /// Read off the text for the same reason a 'use' directive is: 'new ' does not parse, and
        /// what follows it is a type signature rather than a node the tree would hold. The trailing
        /// space matters - 'new' with the caret against it is still a name being typed, and the
        /// other collection literals ('new [', 'new (') never reach the pattern because a bracket
        /// is not part of a name.
        /// </summary>
        private string FindNewPrefix(LexemLocation position)
        {
            var caret = IndexOf(position);
            if (caret < 0)
                return null;

            var start = caret;
            while (start > 0 && Source[start - 1] != '\n')
                start--;

            var match = NewExpression.Match(Source.Substring(start, caret - start));
            if (!match.Success)
                return null;

            // the prefix is captured with the dot that separates it from what is being typed
            var prefix = match.Groups["prefix"].Value;
            return prefix.Length == 0 ? "" : prefix.Substring(0, prefix.Length - 1);
        }

        /// <summary>
        /// A 'with type' and the type name being written after it, split the way a 'new' is.
        /// </summary>
        private static readonly Regex WithTypeExpression = new Regex(
            @"(^|[^A-Za-z0-9_])with\s+type\s+(?<prefix>[A-Za-z_][A-Za-z0-9_]*(\.[A-Za-z_][A-Za-z0-9_]*)*\.)?[A-Za-z0-9_]*$",
            RegexOptions.Compiled
        );

        /// <summary>
        /// The namespace the type of a 'with type' block is being written under, "" when the name
        /// is unqualified, or null when the caret is not naming such a type at all.
        ///
        /// Read off the text, as it is after a 'new': a header that stops at its type does not
        /// parse, and the dots in it separate namespaces rather than reaching members.
        /// </summary>
        private string FindWithTypePrefix(LexemLocation position)
        {
            var caret = IndexOf(position);
            if (caret < 0)
                return null;

            var start = caret;
            while (start > 0 && Source[start - 1] != '\n')
                start--;

            var match = WithTypeExpression.Match(Source.Substring(start, caret - start));
            if (!match.Success)
                return null;

            var prefix = match.Groups["prefix"].Value;
            return prefix.Length == 0 ? "" : prefix.Substring(0, prefix.Length - 1);
        }

        /// <summary>
        /// What the caret is completing a member of, or null when it is not completing one at all.
        /// </summary>
        private Receiver FindReceiver(LexemLocation position)
        {
            var caret = IndexOf(position);
            if (caret < 0)
                return null;

            // step back over whatever has been typed of the member name so far
            var index = caret - 1;
            while (index >= 0 && IsNameChar(Source[index]))
                index--;

            if (index < 0)
                return null;

            if (Source[index] == ':' && index > 0 && Source[index - 1] == ':')
                return FindStaticReceiver(index - 1);

            if (Source[index] == '.')
                return FindInstanceReceiver(caret, index);

            // a pipe reads a member of what is to its left exactly as a dot does - 'xs |> Select f'
            // is 'xs.Select f' - but it is written apart from it, so the blanks in between are
            // stepped over before the operator itself can be recognised
            var pipe = index;
            while (pipe >= 0 && (Source[pipe] == ' ' || Source[pipe] == '\t'))
                pipe--;

            return pipe > 0 && Source[pipe] == '>' && Source[pipe - 1] == '|'
                ? FindPipeReceiver(caret, pipe - 1)
                : null;
        }

        /// <summary>
        /// The type named to the left of a '::'.
        ///
        /// No second reading is needed here: the left of a '::' is a type name rather than an
        /// expression, so it can be resolved as written.
        /// </summary>
        private Receiver FindStaticReceiver(int colons)
        {
            var start = colons;
            while (start > 0 && (IsNameChar(Source[start - 1]) || Source[start - 1] == '.'))
                start--;

            var name = Source.Substring(start, colons - start).Trim();
            if (name.Length == 0)
                return null;

            try
            {
                var type = _context.ResolveType(name);

                return ReferenceEquals(type, null)
                    ? null
                    : new Receiver {Type = type, IsStatic = true};
            }
            catch (Exception)
            {
                // not a type, or not one this script can see
                return null;
            }
        }

        /// <summary>
        /// The type of the expression to the left of a '.'.
        ///
        /// 'foo.' does not parse, so the file is read a second time with the accessor blanked out.
        /// Every position before the dot is untouched, so the answer is about the code as written.
        /// </summary>
        private Receiver FindInstanceReceiver(int caret, int dot)
        {
            var receiverEnd = dot;
            if (receiverEnd > 0 && Source[receiverEnd - 1] == '?')
                receiverEnd--;

            if (receiverEnd == 0)
                return null;

            var end = LocationOf(receiverEnd);

            // what the dot binds to is decided by the character before it. A bracket closes a whole
            // expression, and the access applies to all of it - '(a + b).', 'xs.Select(f).'. A name
            // binds only itself, however much happens to end there: the body of 'x -> x.' is an
            // identifier, not the lambda, and 'f x.' passes f a member of x rather than reading a
            // member of the call.
            var closed = Source[receiverEnd - 1];
            var preferWidest = closed == ')' || closed == ']' || closed == '}';

            // blanking the accessor alone keeps whatever follows it on the line, which is what an
            // expression the caret sits inside of needs: 'new [ x. ]' loses its closing bracket -
            // and with it the whole statement - if the rest of the line goes as well. The wider
            // blanking is still tried afterwards, for a tail that does not survive on its own.
            // The argument of a 'with' that has not got as far as its 'do' yet is not an expression
            // either way - the header alone does not parse - so it is given a block. That reading
            // goes first: without it the header is dropped, and a block around it would answer for
            // the position instead.
            var type = TypeOfVariant(CloseWithHeader(receiverEnd, caret), end, preferWidest)
                       ?? TypeOfVariant(BlankAccessor(receiverEnd, caret), end, preferWidest)
                       ?? TypeOfVariant(BlankLineTail(receiverEnd), end, preferWidest);

            return ReferenceEquals(type, null)
                ? null
                : new Receiver {Type = type, IsStatic = false};
        }

        /// <summary>
        /// The type of the expression to the left of a '|&gt;'.
        ///
        /// The whole expression is piped, however much of it there is and however many lines back
        /// it starts: unlike a dot, the operator is not part of what precedes it, so the member is
        /// read from the outermost expression the text before it belongs to.
        /// </summary>
        private Receiver FindPipeReceiver(int caret, int pipe)
        {
            var receiverEnd = pipe;
            while (receiverEnd > 0 && char.IsWhiteSpace(Source[receiverEnd - 1]))
                receiverEnd--;

            if (receiverEnd == 0)
                return null;

            var end = LocationOf(receiverEnd - 1);

            var type = TypeCoveringInVariant(BlankAccessor(pipe, caret), end)
                       ?? TypeCoveringInVariant(BlankLineTail(pipe), end);

            return ReferenceEquals(type, null)
                ? null
                : new Receiver {Type = type, IsStatic = false};
        }

        /// <summary>
        /// Reads a patched version of the file and asks it what ends at a position.
        /// </summary>
        private TypeEntry TypeOfVariant(string patched, LexemLocation end, bool preferWidest)
        {
            if (patched == null)
                return null;

            using (var variant = _analyzer.AnalyzeVariant(patched, _baseDirectory))
                return variant.TypeEndingAt(end, preferWidest);
        }

        /// <summary>
        /// Reads a patched version of the file and asks it what a position is inside of.
        /// </summary>
        private TypeEntry TypeCoveringInVariant(string patched, LexemLocation position)
        {
            if (patched == null)
                return null;

            using (var variant = _analyzer.AnalyzeVariant(patched, _baseDirectory))
                return variant.TypeCovering(position);
        }

        /// <summary>
        /// Whether a character can be part of a name.
        /// </summary>
        private static bool IsNameChar(char ch)
        {
            return char.IsLetterOrDigit(ch) || ch == '_';
        }

        /// <summary>
        /// What a member is being completed on, and how it is being reached.
        /// </summary>
        private sealed class Receiver
        {
            public TypeEntry Type;
            public bool IsStatic;
        }

        /// <summary>
        /// Replaces the accessor being completed - the '.', and the part of the member name that
        /// has been typed so far - with spaces, leaving the rest of the line where it was.
        /// </summary>
        private string BlankAccessor(int from, int caret)
        {
            var end = caret;
            while (end < Source.Length && IsNameChar(Source[end]))
                end++;

            return Source.Substring(0, from) + new string(' ', end - from) + Source.Substring(end);
        }

        /// <summary>
        /// Replaces the rest of the line after a point with spaces, leaving every position before
        /// it - and every other line - exactly where it was.
        /// </summary>
        private string BlankLineTail(int from)
        {
            var end = from;
            while (end < Source.Length && Source[end] != '\r' && Source[end] != '\n')
                end++;

            return Source.Substring(0, from) + new string(' ', end - from) + Source.Substring(end);
        }

        /// <summary>
        /// Replaces the accessor being completed with the block an unfinished 'with' header is
        /// missing. Returns null when no 'with' is written on the line before that point, or when
        /// something follows the accessor - a header that goes on is not one to finish.
        /// Every position up to the point stays where it was.
        /// </summary>
        private string CloseWithHeader(int from, int caret)
        {
            var start = from;
            while (start > 0 && Source[start - 1] != '\n')
                start--;

            if (!WithHeader.IsMatch(Source.Substring(start, from - start)))
                return null;

            var end = caret;
            while (end < Source.Length && IsNameChar(Source[end]))
                end++;

            for (var idx = end; idx < Source.Length && Source[idx] != '\r' && Source[idx] != '\n'; idx++)
            {
                if (!char.IsWhiteSpace(Source[idx]))
                    return null;
            }

            return Source.Substring(0, from) + " do ()" + Source.Substring(end);
        }

        /// <summary>
        /// A 'with' somewhere on a line.
        /// </summary>
        private static readonly Regex WithHeader = new Regex(@"(^|[^A-Za-z0-9_])with\s", RegexOptions.Compiled);

        /// <summary>
        /// The bound type of an expression that ends at a position.
        ///
        /// More than one ends there - 'f x' ends where its argument does, and 'x -> x' where its
        /// body does - so the caller says which of the two nesting levels the access binds to.
        ///
        /// Nothing ends there at all when the expression was written in parentheses - '(x)' is the
        /// node 'x' with a span that covers the brackets - so an expression that merely surrounds
        /// the position answers as well, the innermost one first.
        /// </summary>
        internal TypeEntry TypeEndingAt(LexemLocation location, bool preferWidest = true)
        {
            TypeEntry ending = null;
            var endingStart = preferWidest ? (Line: int.MaxValue, Offset: int.MaxValue) : (Line: int.MinValue, Offset: int.MinValue);

            TypeEntry around = null;
            var aroundSize = int.MaxValue;

            foreach (var curr in AllNodes())
            {
                var type = _context.FindExpressionType(curr);
                if (ReferenceEquals(type, null))
                    continue;

                // 'let z = x' ends exactly where 'x' does and is wider, but it is a statement
                // rather than a value: nothing is being completed on the absence of a value
                if (type.IsVoid())
                    continue;

                if (curr.EndLocation.Line == location.Line && curr.EndLocation.Offset == location.Offset)
                {
                    var start = (curr.StartLocation.Line, curr.StartLocation.Offset);
                    var better = preferWidest ? start.CompareTo(endingStart) < 0 : start.CompareTo(endingStart) > 0;
                    if (better)
                    {
                        ending = type;
                        endingStart = start;
                    }

                    continue;
                }

                if (!Contains(SpanOf(curr), location))
                    continue;

                var size = SpanSize(curr);
                if (size >= aroundSize)
                    continue;

                around = type;
                aroundSize = size;
            }

            return ending ?? around;
        }

        /// <summary>
        /// The bound type of the widest expression that covers a position.
        ///
        /// What a pipe applies to cannot be looked up by where its text ends: an invocation written
        /// across several lines closes on the line break after it rather than on its last argument,
        /// so 'xs |> Where f' does not end where the 'f' does. What the position is inside of
        /// answers instead, and the outermost of those is the whole expression being piped.
        /// </summary>
        internal TypeEntry TypeCovering(LexemLocation location)
        {
            TypeEntry best = null;
            var bestStart = (Line: int.MaxValue, Offset: int.MaxValue);

            foreach (var curr in AllNodes())
            {
                var type = _context.FindExpressionType(curr);
                if (ReferenceEquals(type, null) || type.IsVoid())
                    continue;

                if (!Contains(SpanOf(curr), location))
                    continue;

                // spans nest, so the one that starts earliest is the outermost of those covering
                // the position - no statement among them, those have no value to pipe
                var start = (curr.StartLocation.Line, curr.StartLocation.Offset);
                if (start.CompareTo(bestStart) >= 0)
                    continue;

                best = type;
                bestStart = start;
            }

            return best;
        }

        /// <summary>
        /// A rough measure of how much source a node covers, for picking the innermost of several.
        /// </summary>
        private static int SpanSize(NodeBase node)
        {
            var lines = node.EndLocation.Line - node.StartLocation.Line;
            return lines * 1000 + (lines == 0 ? node.EndLocation.Offset - node.StartLocation.Offset : 0);
        }

        /// <summary>
        /// Every node in the tree.
        /// </summary>
        private IEnumerable<NodeBase> AllNodes()
        {
            var pending = new Stack<NodeBase>(_parser.Nodes.Where(x => x != null));

            while (pending.Count > 0)
            {
                var curr = pending.Pop();
                yield return curr;

                foreach (var child in curr.GetChildren())
                {
                    if (child?.Node != null)
                        pending.Push(child.Node);
                }
            }
        }

        #endregion

        #region Source positions

        /// <summary>
        /// The index in the source of a line-and-offset position.
        /// </summary>
        private int IndexOf(LexemLocation position)
        {
            var starts = LineStarts;

            if (position.Line < 1 || position.Line > starts.Length)
                return -1;

            var index = starts[position.Line - 1] + position.Offset - 1;
            return index < 0 || index > Source.Length ? -1 : index;
        }

        /// <summary>
        /// The line-and-offset position of an index in the source: the inverse of IndexOf.
        /// </summary>
        private LexemLocation LocationOf(int index)
        {
            var starts = LineStarts;
            var line = 0;

            while (line + 1 < starts.Length && starts[line + 1] <= index)
                line++;

            return new LexemLocation {Line = line + 1, Offset = index - starts[line] + 1};
        }

        /// <summary>
        /// Where every line of the source begins.
        /// </summary>
        private int[] LineStarts
        {
            get
            {
                if (_lineStarts != null)
                    return _lineStarts;

                var starts = new List<int> {0};

                for (var i = 0; i < Source.Length; i++)
                {
                    if (Source[i] == '\n')
                        starts.Add(i + 1);
                }

                return _lineStarts = starts.ToArray();
            }
        }

        private int[] _lineStarts;

        #endregion

        #region Descriptions

        /// <summary>
        /// Describes a .NET method.
        /// </summary>
        /// <param name="method">The method as reflection reports it.</param>
        /// <param name="arguments">What to call the generic parameters its signature mentions.</param>
        /// <param name="skip">
        /// How many leading parameters are not written at the call site. One, for an extension
        /// method: its receiver goes to the left of the dot rather than into the brackets.
        /// </param>
        private static string Describe(MethodInfo method, IDictionary<string, string> arguments = null, int skip = 0)
        {
            var args = string.Join(" ", method.GetParameters().Skip(skip).Select(x => $"{x.Name}:{TypeNames.Of(x.ParameterType, arguments)}"));
            return $"{method.Name}:{TypeNames.Of(method.ReturnType, arguments)}{(args.Length > 0 ? " (" + args + ")" : "")}";
        }

        /// <summary>
        /// Describes an extension method as the receiver sees it.
        ///
        /// An extension method is declared over its own parameters, and reflection reports it that
        /// way: the Where of an int[] is offered as taking a Func&lt;TSource, bool&gt;, which is not
        /// a thing anybody can write. The receiver pins those parameters down, so it is asked.
        /// </summary>
        private string DescribeExtension(MethodInfo method, TypeEntry type)
        {
            return Describe(method, ExtensionArgumentsOf(method, type), 1);
        }

        /// <summary>
        /// What the generic parameters of an extension method are, once the receiver has been
        /// matched against the one parameter it is passed as. Null when it does not pin them down.
        /// </summary>
        private IDictionary<string, string> ExtensionArgumentsOf(MethodInfo method, TypeEntry type)
        {
            var parameters = method.GetGenericArguments();
            if (parameters.Length == 0)
                return null;

            try
            {
                var values = GenericHelper.ResolveMethodGenericsByArgs(
                    _context.Resolver,
                    new[] {method.GetParameters()[0].ParameterType},
                    new[] {type.Materialize()},
                    parameters
                );

                var result = new Dictionary<string, string>();

                for (var idx = 0; idx < parameters.Length && idx < values.Length; idx++)
                    result[parameters[idx].Name] = TypeNames.Of(values[idx]);

                return result;
            }
            catch (Exception)
            {
                // a parameter the receiver says nothing about cannot be named, and the name the
                // declaration gave it is still an honest answer
                return null;
            }
        }

        /// <summary>
        /// The words that are always valid to write.
        /// </summary>
        /// <summary>
        /// The words that may open an entry of a 'declare' block, in the order a block is
        /// usually written: a reference comes before the names it makes available.
        /// </summary>
        private static readonly string[] DeclarationKeywords =
        {
            "reference", "type", "fun", "var", "let"
        };

        private static readonly string[] Keywords =
        {
            "declare", "use", "record", "type", "fun", "pure", "let", "var", "new", "if", "then",
            "else", "while", "do", "for", "in", "try", "catch", "finally", "throw", "match", "with",
            "case", "when", "yield", "await", "using", "not", "is", "as", "of", "ref", "typeof",
            "default", "true", "false", "null"
        };

        #endregion
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Lens.Compiler;
using Lens.Lexer;
using Lens.Resolver;
using Lens.SyntaxTree;
using Lens.SyntaxTree.ControlFlow;
using Lens.SyntaxTree.Declarations;
using Lens.SyntaxTree.Declarations.Functions;
using Lens.SyntaxTree.Declarations.Locals;
using Lens.SyntaxTree.Declarations.Types;
using Lens.SyntaxTree.Expressions;
using Lens.SyntaxTree.Expressions.GetSet;
using Lens.SyntaxTree.Expressions.Instantiation;
using Lens.SyntaxTree.Literals;
using Lens.SyntaxTree.Operators.TypeBased;
using Lens.SyntaxTree.PatternMatching;
using Lens.SyntaxTree.PatternMatching.Rules;
using Lens.Translations;
using Lens.Utils;

namespace Lens.Parser
{
    internal partial class LensParser
    {
        #region Constructor

        public LensParser(IEnumerable<Lexem> lexems)
            : this(lexems, false)
        {
        }

        /// <summary>
        /// Parses a stream of lexems.
        /// </summary>
        /// <param name="lexems">Source lexems.</param>
        /// <param name="tolerant">
        /// Whether the first mistake should stop everything, or the parser should record it, skip
        /// to the next statement and carry on. See <see cref="Failures"/>.
        /// </param>
        public LensParser(IEnumerable<Lexem> lexems, bool tolerant)
        {
            _lexems = lexems.ToArray();
            _tolerant = tolerant;
            Failures = new List<LensCompilerException>();

            Nodes = tolerant
                ? ParseMainTolerant()
                : ParseMain().ToList();
        }

        #endregion

        #region Fields

        /// <summary>
        /// Generated list of nodes.
        /// </summary>
        public List<NodeBase> Nodes { get; private set; }

        /// <summary>
        /// Everything that went wrong, in a tolerant run. Always empty otherwise, because the first
        /// problem is thrown instead.
        /// </summary>
        public List<LensCompilerException> Failures { get; }

        /// <summary>
        /// Whether the parser recovers from a mistake instead of throwing it.
        /// </summary>
        private readonly bool _tolerant;

        /// <summary>
        /// Source list of lexems.
        /// </summary>
        private readonly Lexem[] _lexems;

        /// <summary>
        /// Current index of the lexem in the stream.
        /// </summary>
        private int _lexemId;

        /// <summary>
        /// How many 'with' arguments are being parsed right now. Inside one, the word 'get' ends
        /// the expression instead of being a name in it.
        /// </summary>
        private int _withHeaderDepth;

        /// <summary>
        /// The contextual keyword that makes a 'with' expression produce the value of its block.
        /// </summary>
        private const string WithGetKeyword = "get";

        #endregion

        #region Globals

        /// <summary>
        /// main                                        = stmt { NL stmt } EOF
        /// </summary>
        private IEnumerable<NodeBase> ParseMain()
        {
            yield return ParseStmt();

            while (!Check(LexemType.Eof))
            {
                if (!IsStmtSeparator())
                {
                    if (Peek(LexemType.Assign))
                        Error(ParserMessages.AssignLvalueExpected);
                    else
                        Error(ParserMessages.NewlineSeparatorExpected);
                }

                yield return ParseStmt();
            }
        }

        /// <summary>
        /// stmt                                        = declare_block | using | [ attributes ] ( record_def | type_def | fun_def ) | local_stmt
        /// </summary>
        private NodeBase ParseStmt()
        {
            return Attempt(ParseDeclareBlock)
                   ?? Attempt(ParseUsing)
                   ?? Attempt(ParseAttributedDef)
                   ?? Attempt(ParseRecordDef)
                   ?? Attempt(ParseTypeDef)
                   ?? Attempt(ParseFunDef)
                   ?? Ensure(ParseLocalStmt, ParserMessages.UnknownStatement);
        }

        #endregion

        #region Namespace & type signatures

        /// <summary>
        /// namespace                                   = identifier { "." identifier }
        /// </summary>
        private TypeSignature ParseNamespace()
        {
            return Bind(() =>
                {
                    if (!Peek(LexemType.Identifier))
                        return null;

                    var identifier = GetValue();
                    if (!Peek(LexemType.Dot))
                        return new TypeSignature(identifier);

                    var sb = new StringBuilder(identifier);
                    while (Check(LexemType.Dot))
                    {
                        identifier = Ensure(LexemType.Identifier, ParserMessages.IdentifierExpected).Value;
                        sb.Append(".");
                        sb.Append(identifier);
                    }

                    return new TypeSignature(sb.ToString());
                }
            );
        }

        /// <summary>
        /// type                                        = namespace [ type_args ] { "[]" | "[" int "d" "]" | "?" | "~" }
        /// </summary>
        private TypeSignature ParseType()
        {
            var node = Attempt(ParseNamespace);
            if (node == null)
                return null;

            var args = Attempt(ParseTypeArgs);
            if (args != null)
                node = new TypeSignature(node.Name, args.ToArray());

            while (true)
            {
                if (Peek(LexemType.SquareOpen, LexemType.SquareClose))
                {
                    node = new TypeSignature(null, "[]", node);
                    Skip(2);
                }

                // 'int[2d]', 'int[3d]': the rank is spelled out. 'int[1d]' is another way of
                // writing 'int[]', because a rank-1 array with a lower bound is not a type LENS
                // can produce, and pretending otherwise would give '[1d]' a meaning nobody wants
                else if (PeekArrayRank(out var rank, out var rankLength))
                {
                    node = new TypeSignature(null, rank == 1 ? "[]" : "[" + rank + "d]", node);
                    Skip(rankLength);
                }

                // "?[" lexes as a null-safe indexer, but in a type signature it starts an array of nullables
                else if (Peek(LexemType.NullSafeSquareOpen, LexemType.SquareClose))
                {
                    node = new TypeSignature(null, "[]", new TypeSignature(null, "?", node));
                    Skip(2);
                }

                else if (Check(LexemType.Tilde))
                    node = new TypeSignature(null, "~", node);

                else if (Check(LexemType.QuestionMark))
                    node = new TypeSignature(null, "?", node);

                else
                    return node;
            }
        }

        /// <summary>
        /// Checks whether the current position spells an array rank suffix - '[' int 'd' ']' -
        /// and reports the rank along with the number of lexems it occupies.
        ///
        /// The lexer has no '2d' literal, so this is an int followed by the identifier 'd'.
        /// </summary>
        private bool PeekArrayRank(out int rank, out int length)
        {
            rank = 0;
            length = 0;

            if (!Peek(LexemType.SquareOpen, LexemType.Int, LexemType.Identifier, LexemType.SquareClose))
                return false;

            if (_lexems[_lexemId + 2].Value != "d")
                return false;

            if (!int.TryParse(_lexems[_lexemId + 1].Value, out rank) || rank < 1)
                return false;

            length = 4;
            return true;
        }

        /// <summary>
        /// type_args                                   = "<" type { "," type } ">"
        /// </summary>
        private List<TypeSignature> ParseTypeArgs()
        {
            if (!Check(LexemType.Less))
                return null;

            var arg = Attempt(ParseType);
            if (arg == null)
                return null;

            if (!PeekAny(new[] {LexemType.Comma, LexemType.Greater}))
                return null;

            var list = new List<TypeSignature> {arg};
            while (Check(LexemType.Comma))
                list.Add(Ensure(ParseType, ParserMessages.TypeArgumentExpected));

            Ensure(LexemType.Greater, ParserMessages.SymbolExpected, '>');
            return list;
        }

        /// <summary>
        /// type_params                                 = "&lt;" type_param { "," type_param } "&gt;"
        ///
        /// Unlike type_args, this is a declaration site: after the name of the declared entity
        /// a "&lt;" cannot start anything else, so there is no need to backtrack.
        /// </summary>
        private List<TypeParameterDefinition> ParseTypeParams()
        {
            if (!Check(LexemType.Less))
                return null;

            var list = new List<TypeParameterDefinition> {Bind(ParseTypeParam)};
            while (Check(LexemType.Comma))
                list.Add(Bind(ParseTypeParam));

            Ensure(LexemType.Greater, ParserMessages.SymbolExpected, '>');
            return list;
        }

        /// <summary>
        /// type_param                                  = identifier [ "=" type_constraints ]
        /// type_constraints                            = type_constraint { "&amp;" type_constraint }
        /// </summary>
        private TypeParameterDefinition ParseTypeParam()
        {
            var node = new TypeParameterDefinition();
            node.Name = Ensure(LexemType.Identifier, ParserMessages.TypeParameterExpected).Value;

            if (Check(LexemType.Assign))
            {
                ParseTypeConstraint(node);
                while (Check(LexemType.BitAnd))
                    ParseTypeConstraint(node);
            }

            return node;
        }

        /// <summary>
        /// type_constraint                             = "class" | "struct" | "new" | type
        ///
        /// Note that "class" and "struct" are ordinary identifiers everywhere else in the language.
        /// Inside a constraint list they always win over a host type of the same name.
        /// </summary>
        private void ParseTypeConstraint(TypeParameterDefinition node)
        {
            if (Check(LexemType.New))
            {
                node.RequiresDefaultCtor = true;
                node.Keywords.Add("new");
                return;
            }

            if (PeekContextualKeyword("class"))
            {
                Skip();
                node.IsReferenceType = true;
                node.Keywords.Add("class");
                return;
            }

            if (PeekContextualKeyword("struct"))
            {
                Skip();
                node.IsValueType = true;
                node.Keywords.Add("struct");
                return;
            }

            node.TypeConstraints.Add(Ensure(ParseType, ParserMessages.TypeConstraintExpected));
        }

        /// <summary>
        /// Checks if the current lexem is the given contextual keyword: a word that is a keyword
        /// inside one construct and an ordinary identifier everywhere else.
        /// </summary>
        private bool PeekContextualKeyword(string keyword)
        {
            return Peek(LexemType.Identifier) && _lexems[_lexemId].Value == keyword;
        }

        #endregion

        #region Declarations

        /// <summary>
        /// declare_block                               = "declare" INDENT declare_stmt { NL declare_stmt } DEDENT
        /// </summary>
        private DeclarationBlockNode ParseDeclareBlock()
        {
            if (!Check(LexemType.Declare))
                return null;

            var node = new DeclarationBlockNode();

            Ensure(LexemType.Indent, ParserMessages.DeclareIndentExpected);
            node.Entries.Add(Bind(ParseDeclareStmt));

            while (!Check(LexemType.Dedent))
            {
                Ensure(LexemType.NewLine, ParserMessages.DeclareSeparatorExpected);
                node.Entries.Add(Bind(ParseDeclareStmt));
            }

            return node;
        }

        /// <summary>
        /// declare_stmt                                = declare_ref | declare_prop | declare_fun | declare_type
        /// </summary>
        private DeclarationEntryBase ParseDeclareStmt()
        {
            var node = ParseDeclareReference()
                       ?? ParseDeclareProperty()
                       ?? ParseDeclareFunction()
                       ?? (DeclarationEntryBase) ParseDeclareTypeAlias();

            if (node == null)
                Error(ParserMessages.DeclarationExpected);

            return node;
        }

        /// <summary>
        /// declare_ref                                 = "reference" string
        /// </summary>
        private DeclaredReference ParseDeclareReference()
        {
            if (!PeekContextualKeyword("reference"))
                return null;

            Skip();

            var node = new DeclaredReference();
            node.Path = Ensure(LexemType.String, ParserMessages.DeclareReferencePathExpected).Value;

            return node;
        }

        /// <summary>
        /// declare_prop                                = ( "var" | "let" ) identifier ":" type
        /// </summary>
        private DeclaredProperty ParseDeclareProperty()
        {
            bool isMutable;

            if (Check(LexemType.Var))
                isMutable = true;
            else if (Check(LexemType.Let))
                isMutable = false;
            else
                return null;

            var node = new DeclaredProperty {IsMutable = isMutable};

            node.Name = Ensure(LexemType.Identifier, ParserMessages.DeclarePropertyIdentifierExpected).Value;
            Ensure(LexemType.Colon, ParserMessages.SymbolExpected, ':');
            node.Type = Ensure(ParseType, ParserMessages.DeclarePropertyTypeExpected);

            return node;
        }

        /// <summary>
        /// declare_fun                                 = "fun" identifier [ ":" type ] [ fun_args ]
        ///
        /// This is fun_def without the body, and without the two things a body is what makes
        /// meaningful: "pure" says something about an implementation the host owns, and generic
        /// parameters have no counterpart in a registered MethodInfo that could be checked.
        /// </summary>
        private DeclaredFunction ParseDeclareFunction()
        {
            if (Peek(LexemType.Pure))
                Error(ParserMessages.DeclarePureNotAllowed);

            if (!Check(LexemType.Fun))
                return null;

            var node = new DeclaredFunction();

            node.Name = Ensure(LexemType.Identifier, ParserMessages.FunctionIdentifierExpected).Value;

            if (Peek(LexemType.Less))
                Error(ParserMessages.DeclareGenericNotAllowed);

            if (Check(LexemType.Colon))
                node.ReturnTypeSignature = Ensure(ParseType, ParserMessages.FunctionReturnExpected);

            node.Arguments = Attempt(() => ParseFunArgs(true)) ?? new List<FunctionArgument>();

            return node;
        }

        /// <summary>
        /// declare_type                                = "type" identifier "=" type
        /// </summary>
        private DeclaredTypeAlias ParseDeclareTypeAlias()
        {
            if (!Check(LexemType.Type))
                return null;

            var node = new DeclaredTypeAlias();

            node.Alias = Ensure(LexemType.Identifier, ParserMessages.TypeIdentifierExpected).Value;
            Ensure(LexemType.Assign, ParserMessages.SymbolExpected, '=');
            node.Type = Ensure(ParseType, ParserMessages.DeclareTypeAliasTargetExpected);

            return node;
        }

        #endregion

        #region Structures

        /// <summary>
        /// [ attributes ] ( record_def | type_def | fun_def )
        ///
        /// The attributes and the declaration they are written above.
        /// </summary>
        private NodeBase ParseAttributedDef()
        {
            var attributes = ParseAttributes();
            if (attributes.Count == 0)
                return null;

            var node = Attempt(ParseRecordDef)
                       ?? Attempt(ParseTypeDef)
                       ?? Attempt(ParseFunDef) as NodeBase;

            if (node == null)
                Error(ParserMessages.AttributeTargetExpected);

            ((IAttributeTarget) node).Attributes = attributes;
            return node;
        }

        /// <summary>
        /// [ attributes ] ( record_stmt | type_stmt )
        ///
        /// The attributes and the record field or the type label they are written above. They are
        /// not a part of the entry's own location, which is where its name is looked for.
        /// </summary>
        private T ParseAttributedEntry<T>(Func<T> getter)
            where T : LocationEntity, IAttributeTarget
        {
            var attributes = ParseAttributes();
            if (attributes.Count > 0 && !Peek(LexemType.Identifier))
                Error(ParserMessages.AttributeTargetExpected);

            var entry = Bind(getter);
            entry.Attributes = attributes;
            return entry;
        }

        /// <summary>
        /// attributes                                  = attribute NL { attribute NL }
        /// </summary>
        private List<AttributeNode> ParseAttributes()
        {
            var attributes = new List<AttributeNode>();

            while (Peek(LexemType.AtSign))
            {
                attributes.Add(Bind(ParseAttribute));

                // where the block ends, it is the declaration that is missing rather than the newline
                if (!PeekAny(LexemType.Eof, LexemType.Dedent))
                    Ensure(LexemType.NewLine, ParserMessages.AttributeSeparatorExpected);
            }

            return attributes;
        }

        /// <summary>
        /// attribute                                   = "@" namespace { get_expr } { attribute_named_arg }
        /// </summary>
        private AttributeNode ParseAttribute()
        {
            Ensure(LexemType.AtSign, ParserMessages.SymbolExpected, '@');

            var node = new AttributeNode {Name = Ensure(ParseNamespace, ParserMessages.AttributeNameExpected)};

            while (!Peek(LexemType.Identifier, LexemType.Assign))
            {
                var argument = Attempt(ParseGetExpr);
                if (argument == null)
                    return node;

                node.Arguments.Add(argument);
            }

            while (Peek(LexemType.Identifier, LexemType.Assign))
                node.NamedArguments.Add(Bind(ParseAttributeNamedArgument));

            var position = _lexemId;
            if (Attempt(ParseGetExpr) != null)
            {
                _lexemId = position;
                Error(ParserMessages.AttributePositionalArgumentAfterNamed);
            }

            return node;
        }

        /// <summary>
        /// attribute_named_arg                         = identifier "=" get_expr
        /// </summary>
        private AttributeNamedArgument ParseAttributeNamedArgument()
        {
            var name = Ensure(LexemType.Identifier, ParserMessages.AttributeNameExpected);
            Ensure(LexemType.Assign, ParserMessages.SymbolExpected, '=');

            return new AttributeNamedArgument
            {
                Name = name.Value,
                NameLocation = name,
                Value = Ensure(ParseGetExpr, ParserMessages.AttributeArgumentValueExpected)
            };
        }

        /// <summary>
        /// using                                       = "using" namespace NL
        /// </summary>
        private UseNode ParseUsing()
        {
            if (!Check(LexemType.Use))
                return null;

            var nsp = Ensure(ParseNamespace, ParserMessages.NamespaceExpected);
            var node = new UseNode {Namespace = nsp.FullSignature};

            return node;
        }

        /// <summary>
        /// record_def                                  = "record" identifier [ type_params ] INDENT [ attributes ] record_stmt { NL [ attributes ] record_stmt } DEDENT
        /// </summary>
        private RecordDefinitionNode ParseRecordDef()
        {
            if (!Check(LexemType.Record))
                return null;

            var node = new RecordDefinitionNode();

            var recordName = Ensure(LexemType.Identifier, ParserMessages.RecordIdentifierExpected);
            node.Name = recordName.Value;
            node.NameLocation = recordName;
            node.TypeParameters = ParseTypeParams();
            Ensure(LexemType.Indent, ParserMessages.RecordIndentExpected);

            var field = ParseAttributedEntry(ParseRecordStmt);
            node.Entries.Add(field);

            while (!Check(LexemType.Dedent))
            {
                Ensure(LexemType.NewLine, ParserMessages.RecordSeparatorExpected);
                field = ParseAttributedEntry(ParseRecordStmt);
                node.Entries.Add(field);
            }

            return node;
        }

        /// <summary>
        /// record_stmt                                 = identifier ":" type
        /// </summary>
        private RecordField ParseRecordStmt()
        {
            var node = new RecordField();

            node.Name = Ensure(LexemType.Identifier, ParserMessages.RecordFieldIdentifierExpected).Value;
            Ensure(LexemType.Colon, ParserMessages.SymbolExpected, ':');
            node.Type = Ensure(ParseType, ParserMessages.RecordFieldTypeExpected);

            return node;
        }

        /// <summary>
        /// type_def                                    = "type" identifier [ type_params ] INDENT [ attributes ] type_stmt { NL [ attributes ] type_stmt } DEDENT
        /// </summary>
        private TypeDefinitionNode ParseTypeDef()
        {
            if (!Check(LexemType.Type))
                return null;

            var node = new TypeDefinitionNode();

            var typeName = Ensure(LexemType.Identifier, ParserMessages.TypeIdentifierExpected);
            node.Name = typeName.Value;
            node.NameLocation = typeName;
            node.TypeParameters = ParseTypeParams();
            Ensure(LexemType.Indent, ParserMessages.TypeIndentExpected);

            var field = ParseAttributedEntry(ParseTypeStmt);
            node.Entries.Add(field);

            while (!Check(LexemType.Dedent))
            {
                Ensure(LexemType.NewLine, ParserMessages.TypeSeparatorExpected);
                field = ParseAttributedEntry(ParseTypeStmt);
                node.Entries.Add(field);
            }

            return node;
        }

        /// <summary>
        /// type_stmt                                   = identifier [ "of" type ]
        /// </summary>
        private TypeLabel ParseTypeStmt()
        {
            var node = new TypeLabel();

            node.Name = Ensure(LexemType.Identifier, ParserMessages.TypeLabelIdentifierExpected).Value;
            if (Check(LexemType.Of))
                node.TagType = Ensure(ParseType, ParserMessages.TypeLabelTagTypeExpected);

            return node;
        }

        /// <summary>
        /// fun_def                                     = [ "pure" ] "fun" identifier [ type_params ] [ ":" type ] fun_args "->" block
        /// </summary>
        private FunctionNode ParseFunDef()
        {
            var node = new FunctionNode();
            node.IsPure = Check(LexemType.Pure);

            if (!Check(LexemType.Fun))
            {
                if (node.IsPure)
                    Error(ParserMessages.FunctionDefExpected);
                else
                    return null;
            }

            var funName = Ensure(LexemType.Identifier, ParserMessages.FunctionIdentifierExpected);
            node.Name = funName.Value;
            node.NameLocation = funName;
            node.TypeParameters = ParseTypeParams();
            if (Check(LexemType.Colon))
                node.ReturnTypeSignature = Ensure(ParseType, ParserMessages.FunctionReturnExpected);

            node.Arguments = Attempt(() => ParseFunArgs(true)) ?? new List<FunctionArgument>();
            Ensure(LexemType.Arrow, ParserMessages.SymbolExpected, "->");
            node.Body.LoadFrom(Ensure(ParseBlock, ParserMessages.FunctionBodyExpected));

            return node;
        }

        /// <summary>
        /// fun_args                                    = fun_single_arg | fun_many_args
        /// </summary>
        private List<FunctionArgument> ParseFunArgs(bool required = false)
        {
            var single = Attempt(() => ParseFunSingleArg(required));
            if (single != null)
                return new List<FunctionArgument> {single};

            return ParseFunManyArgs(required);
        }

        /// <summary>
        /// fun_arg                                     = identifier [ ":" [ "ref" ] type [ "... " ] ]
        /// </summary>
        private FunctionArgument ParseFunSingleArg(bool required = false)
        {
            if (!Peek(LexemType.Identifier))
                return null;

            var node = new FunctionArgument();
            node.Name = GetValue();

            if (!Check(LexemType.Colon))
            {
                if (required)
                    Error(ParserMessages.SymbolExpected, ":");

                node.Type = TypeEntryCache.Of<UnspecifiedType>();
                return node;
            }

            node.IsRefArgument = Check(LexemType.Ref);
            node.TypeSignature = Ensure(ParseType, ParserMessages.ArgTypeExpected);

            if (Check(LexemType.Ellipsis))
            {
                if (node.IsRefArgument)
                    Error(ParserMessages.VariadicByRef);

                node.IsVariadic = true;
            }

            return node;
        }

        /// <summary>
        /// fun_arg_list                                = "(" { fun_single_arg } ")"
        /// </summary>
        private List<FunctionArgument> ParseFunManyArgs(bool required = false)
        {
            if (!Check(LexemType.ParenOpen))
                return null;

            var args = new List<FunctionArgument>();
            while (!Check(LexemType.ParenClose))
            {
                var arg = Attempt(() => ParseFunSingleArg(required));
                if (arg == null)
                    return null;

                args.Add(arg);
            }

            return args;
        }

        #endregion

        #region Blocks

        /// <summary>
        /// block                                       = local_stmt_list | local_stmt
        /// </summary>
        private CodeBlockNode ParseBlock()
        {
            var many = _tolerant
                ? ParseLocalStmtListTolerant()
                : ParseLocalStmtList().ToList();

            if (many.Count > 0)
                return new CodeBlockNode {Statements = many};

            var single = ParseLocalStmt();
            if (single != null)
                return new CodeBlockNode {single};

            return null;
        }

        /// <summary>
        /// local_stmt_list                             = INDENT local_stmt { NL local_stmt } DEDENT
        /// </summary>
        private IEnumerable<NodeBase> ParseLocalStmtList()
        {
            if (!Check(LexemType.Indent))
                yield break;

            yield return Ensure(ParseLocalStmt, ParserMessages.ExpressionExpected);

            while (!Check(LexemType.Dedent))
            {
                if (!IsStmtSeparator())
                    Error(ParserMessages.NewlineSeparatorExpected);
                yield return Ensure(ParseLocalStmt, ParserMessages.ExpressionExpected);
            }
        }

        /// <summary>
        /// local_stmt                                  = yield_stmt | name_def_stmt | set_stmt | expr
        /// </summary>
        private NodeBase ParseLocalStmt()
        {
            if (Peek(LexemType.PassLeft))
                Error(ParserMessages.ArgumentPassIndentExpected);

            if (Peek(LexemType.PassRight))
                Error(ParserMessages.MethodPassIndentExpected);

            return Attempt(ParseYieldStmt)
                   ?? Attempt(ParseNameDefStmt)
                   ?? Attempt(ParseSetStmt)
                   ?? Attempt(ParseExpr);
        }

        /// <summary>
        /// yield_stmt                                  = "yield" [ "from" ] line_expr
        /// </summary>
        private YieldNode ParseYieldStmt()
        {
            if (!Check(LexemType.Yield))
                return null;

            // 'from' is not a keyword: it only means anything in the one position where a sequence
            // may follow, and everywhere else it stays an ordinary name
            var isSequence = Peek(LexemType.Identifier) && _lexems[_lexemId].Value == "from";
            if (isSequence)
                Skip();

            return new YieldNode
            {
                IsSequence = isSequence,
                Expression = Ensure(ParseLineExpr, ParserMessages.YieldExpressionExpected)
            };
        }

        #endregion

        #region Let & var

        /// <summary>
        /// name_def_stmt                               = var_multi_stmt | var_stmt | let_stmt
        /// </summary>
        private NodeBase ParseNameDefStmt()
        {
            return Attempt(ParseMultiVarStmt)
                   ?? Attempt(ParseVarStmt)
                   ?? Attempt(ParseLetStmt) as NodeBase;
        }

        /// <summary>
        /// var_multi_stmt                              = "var" identifier [ { "," identifier } ] ":" type
        /// </summary>
        private MultiVarNode ParseMultiVarStmt()
        {
            if (!Check(LexemType.Var))
                return null;

            var names = new List<string>();
            names.Add(Ensure(LexemType.Identifier, ParserMessages.VarIdentifierExpected).Value);

            while (Check(LexemType.Comma))
                names.Add(Ensure(LexemType.Identifier, ParserMessages.VarIdentifierExpected).Value);

            // fall back to var_stmt
            if (names.Count == 1 && Check(LexemType.Assign))
                return null;

            Ensure(LexemType.Colon, ParserMessages.SymbolExpected, ':');
            var type = Ensure(ParseType, ParserMessages.VarTypeExpected);

            // a single name with a value is a var_stmt that spells out its type
            if (names.Count == 1 && Peek(LexemType.Assign))
                return null;

            return new MultiVarNode
            {
                Names = names.ToArray(),
                Type = type
            };
        }

        /// <summary>
        /// var_stmt                                    = "var" identifier [ ":" type ] "=" expr
        /// </summary>
        private VarNode ParseVarStmt()
        {
            if (!Check(LexemType.Var))
                return null;

            var node = new VarNode();
            node.Name = Ensure(LexemType.Identifier, ParserMessages.VarIdentifierExpected).Value;

            if (Check(LexemType.Colon))
                node.Type = Ensure(ParseType, ParserMessages.VarTypeExpected);

            Ensure(LexemType.Assign, ParserMessages.SymbolExpected, '=');

            node.Value = Ensure(ParseExpr, ParserMessages.InitExpressionExpected);

            return node;
        }

        /// <summary>
        /// let_stmt                                    = "let" identifier [ ":" type ] "=" expr
        /// </summary>
        private LetNode ParseLetStmt()
        {
            if (!Check(LexemType.Let))
                return null;

            var node = new LetNode();
            node.Name = Ensure(LexemType.Identifier, ParserMessages.VarIdentifierExpected).Value;

            if (Check(LexemType.Colon))
                node.Type = Ensure(ParseType, ParserMessages.VarTypeExpected);

            Ensure(LexemType.Assign, ParserMessages.SymbolExpected, '=');
            node.Value = Ensure(ParseExpr, ParserMessages.InitExpressionExpected);

            return node;
        }

        #endregion

        #region Assignment

        /// <summary>
        /// set_stmt                                    = set_id_stmt | set_stmbr_stmt | set_any_stmt
        /// </summary>
        private NodeBase ParseSetStmt()
        {
            return Attempt(ParseSetIdStmt)
                   ?? Attempt(ParseSetStmbrStmt)
                   ?? Attempt(ParseSetAnyStmt);
        }

        /// <summary>
        /// set_id_stmt                                 = identifier assignment_op expr
        /// </summary>
        private NodeBase ParseSetIdStmt()
        {
            if (!Peek(LexemType.Identifier))
                return null;

            var node = new SetIdentifierNode();
            node.Identifier = GetValue();

            if (Check(LexemType.Assign))
            {
                node.Value = Ensure(ParseExpr, ParserMessages.ExpressionExpected);
                return node;
            }

            if (PeekAny(BinaryOperators) && Peek(1, LexemType.Assign))
            {
                var opType = _lexems[_lexemId].Type;
                Skip(2);
                node.Value = Ensure(ParseExpr, ParserMessages.ExpressionExpected);
                return new ShortAssignmentNode(opType, node);
            }

            return null;
        }

        /// <summary>
        /// set_stmbr_stmt                              = type "::" identifier assignment_op expr
        /// </summary>
        private NodeBase ParseSetStmbrStmt()
        {
            var type = Attempt(ParseType);
            if (type == null)
                return null;

            if (!Check(LexemType.DoubleСolon))
                return null;

            var node = new SetMemberNode();
            node.StaticType = type;
            node.MemberName = Ensure(LexemType.Identifier, ParserMessages.MemberNameExpected).Value;

            if (Check(LexemType.Assign))
            {
                node.Value = Ensure(ParseExpr, ParserMessages.ExpressionExpected);
                return node;
            }

            if (PeekAny(BinaryOperators) && Peek(1, LexemType.Assign))
            {
                var opType = _lexems[_lexemId].Type;
                Skip(2);
                node.Value = Ensure(ParseExpr, ParserMessages.ExpressionExpected);
                return new ShortAssignmentNode(opType, node);
            }

            return null;
        }

        /// <summary>
        /// set_any_stmt                                = lvalue_expr assignment_op expr
        /// </summary>
        private NodeBase ParseSetAnyStmt()
        {
            var node = Attempt(ParseLvalueExpr);
            if (node == null)
                return null;

            if (Check(LexemType.Assign))
            {
                EnsureNoNullSafeAccessor(node);
                var expr = Ensure(ParseExpr, ParserMessages.AssignExpressionExpected);
                return MakeSetter(node, expr);
            }

            if (PeekAny(BinaryOperators) && Peek(1, LexemType.Assign))
            {
                EnsureNoNullSafeAccessor(node);
                var opType = _lexems[_lexemId].Type;
                Skip(2);
                var expr = Ensure(ParseExpr, ParserMessages.AssignExpressionExpected);
                return new ShortAssignmentNode(opType, MakeSetter(node, expr));
            }

            return null;
        }

        #endregion

        #region Lvalues

        /// <summary>
        /// lvalue_expr                                 = lvalue_name_expr | lvalue_paren_expr
        /// </summary>
        private NodeBase ParseLvalueExpr()
        {
            return Attempt(ParseLvalueNameExpr)
                   ?? Attempt(ParseLvalueParenExpr);
        }

        /// <summary>
        /// lvalue_name_expr                            = lvalue_name { accessor }
        /// </summary>
        private NodeBase ParseLvalueNameExpr()
        {
            var node = Attempt(ParseLvalueName);
            if (node == null)
                return null;

            while (true)
            {
                var acc = Attempt(ParseAccessor);
                if (acc == null)
                    return node;

                node = AttachAccessor(node, acc);
            }
        }

        /// <summary>
        /// lvalue_paren_expr                           = paren_expr accessor { accessor }
        /// </summary>
        private NodeBase ParseLvalueParenExpr()
        {
            var node = Attempt(ParseParenExpr);
            if (node == null)
                return null;

            var acc = Attempt(ParseAccessor);
            if (acc == null)
                return null;

            node = AttachAccessor(node, acc);
            while (true)
            {
                acc = Attempt(ParseAccessor);
                if (acc == null)
                    return node;

                node = AttachAccessor(node, acc);
            }
        }

        /// <summary>
        /// lvalue_name                                 = lvalue_stmbr_expr | lvalue_id_expr
        /// </summary>
        private NodeBase ParseLvalueName()
        {
            return Attempt(ParseLvalueStmbrExpr)
                   ?? Attempt(ParseLvalueIdExpr) as NodeBase;
        }

        /// <summary>
        /// lvalue_stmbr_expr                           = type "::" identifier
        /// </summary>
        private GetMemberNode ParseLvalueStmbrExpr()
        {
            var type = Attempt(ParseType);
            if (type == null || !Check(LexemType.DoubleСolon))
                return null;

            var node = new GetMemberNode();
            node.StaticType = type;
            node.MemberName = Ensure(LexemType.Identifier, ParserMessages.MemberNameExpected).Value;
            return node;
        }

        /// <summary>
        /// lvalue_id_expr                              = identifier
        /// </summary>
        private GetIdentifierNode ParseLvalueIdExpr()
        {
            // the word that ends the argument of a 'with' is not a name inside it
            if (_withHeaderDepth > 0 && PeekContextualKeyword(WithGetKeyword))
                return null;

            if (!Peek(LexemType.Identifier))
                return null;

            return new GetIdentifierNode(GetValue());
        }

        #endregion

        #region Accessors

        /// <summary>
        /// get_expr                                    = atom { accessor }
        /// </summary>
        private NodeBase ParseGetExpr()
        {
            var node = Attempt(ParseAtom);
            if (node == null)
                return null;

            var isNullSafe = false;
            while (true)
            {
                var acc = Attempt(ParseAccessor);
                if (acc == null)
                    break;

                isNullSafe |= ((AccessorNodeBase) acc).IsNullSafe;
                node = AttachAccessor(node, acc);
            }

            // the whole chain short-circuits, so the null checks belong to the chain rather than to a link
            return isNullSafe
                ? new NullSafeChainNode {Chain = node}
                : node;
        }

        /// <summary>
        /// get_id_expr                                 = identifier [ type_args ]
        /// </summary>
        private GetIdentifierNode ParseGetIdExpr()
        {
            var node = Attempt(ParseLvalueIdExpr);
            if (node == null)
                return null;

            var hints = Attempt(ParseTypeArgs);
            if (hints != null)
                node.TypeHints = hints;

            return node;
        }

        /// <summary>
        /// get_stmbr_expr                              = type "::" identifier [ type_args ]
        /// </summary>
        private GetMemberNode ParseGetStmbrExpr()
        {
            var node = Attempt(ParseLvalueStmbrExpr);
            if (node == null)
                return null;

            var hints = Attempt(ParseTypeArgs);
            if (hints != null)
                node.TypeHints = hints;

            return node;
        }

        /// <summary>
        /// accessor                                    = accessor_idx | accessor_mbr
        /// </summary>
        private NodeBase ParseAccessor()
        {
            return Attempt(ParseAccessorIdx)
                   ?? Attempt(ParseAccessorMbr) as NodeBase;
        }

        /// <summary>
        /// accessor_idx                                = ( "[" | "?[" ) line_expr { ";" line_expr } "]"
        /// </summary>
        private GetIndexNode ParseAccessorIdx()
        {
            var isNullSafe = Check(LexemType.NullSafeSquareOpen);
            if (!isNullSafe && !Check(LexemType.SquareOpen))
                return null;

            var node = new GetIndexNode {IsNullSafe = isNullSafe};
            node.Indexes = new List<NodeBase> {Ensure(ParseLineExpr, ParserMessages.IndexExpressionExpected)};

            // a semicolon separates dimensions, the way it separates the items of any other
            // bracketed list in the language
            while (Check(LexemType.Semicolon))
                node.Indexes.Add(Ensure(ParseLineExpr, ParserMessages.IndexExpressionExpected));

            Ensure(LexemType.SquareClose, ParserMessages.SymbolExpected, ']');
            return node;
        }

        /// <summary>
        /// accessor_mbr                                = ( "." | "?." ) identifier [ type_args ]
        /// </summary>
        private GetMemberNode ParseAccessorMbr()
        {
            var isNullSafe = Check(LexemType.NullSafeDot);
            if (!isNullSafe && !Check(LexemType.Dot))
                return null;

            var node = new GetMemberNode {IsNullSafe = isNullSafe};
            node.MemberName = Ensure(LexemType.Identifier, ParserMessages.MemberNameExpected).Value;

            var args = Attempt(ParseTypeArgs);
            if (args != null)
                node.TypeHints = args;

            return node;
        }

        #endregion

        #region Expression root

        /// <summary>
        /// expr                                        = block_expr | line_expr
        /// </summary>
        private NodeBase ParseExpr()
        {
            return Attempt(ParseBlockExpr)
                   ?? Attempt(ParseLineExpr);
        }

        #endregion

        #region Block control structures

        /// <summary>
        /// block_expr                                  = if_block | while_block | for_block | using_block | with_block | try_stmt | match_block | new_block_expr | invoke_block_expr | invoke_block_pass_expr | lambda_block_expr
        /// </summary>
        private NodeBase ParseBlockExpr()
        {
            return Attempt(ParseIfBlock)
                   ?? Attempt(ParseWhileBlock)
                   ?? Attempt(ParseForBlock)
                   ?? Attempt(ParseUsingBlock)
                   ?? Attempt(ParseWithBlock)
                   ?? Attempt(ParseTryStmt)
                   ?? Attempt(ParseMatchBlock)
                   ?? Attempt(ParseNewBlockExpr)
                   ?? Attempt(ParseInvokeBlockExpr)
                   ?? Attempt(ParseInvokeBlockPassExpr)
                   ?? Attempt(ParseLambdaBlockExpr) as NodeBase;
        }

        /// <summary>
        /// if_block                                    = if_header block [ NL "else" block ]
        /// </summary>
        private IfNode ParseIfBlock()
        {
            var node = Attempt(ParseIfHeader);
            if (node == null)
                return null;

            node.TrueAction = Ensure(ParseBlock, ParserMessages.ConditionBlockExpected);
            if (Check(LexemType.Else))
                node.FalseAction = Ensure(ParseBlock, ParserMessages.CodeBlockExpected);

            return node;
        }

        /// <summary>
        /// while_block                                 = while_header block
        /// </summary>
        private WhileNode ParseWhileBlock()
        {
            var node = Attempt(ParseWhileHeader);
            if (node == null)
                return null;

            node.Body.LoadFrom(Ensure(ParseBlock, ParserMessages.LoopBodyExpected));
            return node;
        }

        /// <summary>
        /// for_block                                   = for_header block
        /// </summary>
        private ForeachNode ParseForBlock()
        {
            var node = Attempt(ParseForHeader);
            if (node == null)
                return null;

            node.Body = Ensure(ParseBlock, ParserMessages.LoopBodyExpected);
            return node;
        }

        /// <summary>
        /// using_block                                 = using_header block
        /// </summary>
        private UsingNode ParseUsingBlock()
        {
            var node = Attempt(ParseUsingHeader);
            if (node == null)
                return null;

            node.Body = Ensure(ParseBlock, ParserMessages.UsingBodyExpected);
            return node;
        }

        /// <summary>
        /// with_block                                  = with_header block
        /// </summary>
        private WithNode ParseWithBlock()
        {
            var node = Attempt(ParseWithHeader);
            if (node == null)
                return null;

            node.Body = Ensure(ParseBlock, ParserMessages.WithBodyExpected);
            return node;
        }

        /// <summary>
        /// try_stmt                                    = "try" block catch_stmt_list [ finally_stmt ]
        /// </summary>
        private TryNode ParseTryStmt()
        {
            if (!Check(LexemType.Try))
                return null;

            var node = new TryNode();
            node.Code = Ensure(ParseBlock, ParserMessages.TryBlockExpected);
            node.CatchClauses = ParseCatchStmtList().ToList();
            node.Finally = Attempt(ParseFinallyStmt);

            if (node.Finally == null && node.CatchClauses.Count == 0)
                Error(ParserMessages.CatchExpected);

            return node;
        }

        /// <summary>
        /// catch_stmt_list                             = catch_stmt { catch_stmt }
        /// </summary>
        private IEnumerable<CatchNode> ParseCatchStmtList()
        {
            while (Peek(LexemType.Catch))
                yield return ParseCatchStmt();
        }

        /// <summary>
        /// catch_stmt                                  = "catch" [ identifier ":" type ] block
        /// </summary>
        private CatchNode ParseCatchStmt()
        {
            if (!Check(LexemType.Catch))
                return null;

            var node = new CatchNode();
            if (Peek(LexemType.Identifier))
            {
                node.ExceptionVariable = GetValue();
                Ensure(LexemType.Colon, ParserMessages.SymbolExpected, ':');
                node.ExceptionType = Ensure(ParseType, ParserMessages.ExceptionTypeExpected);
            }

            node.Code = Ensure(ParseBlock, ParserMessages.ExceptionHandlerExpected);
            return node;
        }

        /// <summary>
        /// finally_stmt                                = "finally" block
        /// </summary>
        private CodeBlockNode ParseFinallyStmt()
        {
            if (!Check(LexemType.Finally))
                return null;

            var block = ParseBlock();
            return block;
        }

        /// <summary>
        /// lambda_block_expr                           = [ fun_args ] "->" block
        /// </summary>
        private LambdaNode ParseLambdaBlockExpr()
        {
            var node = new LambdaNode();
            node.Arguments = Attempt(() => ParseFunArgs()) ?? new List<FunctionArgument>();

            if (!Check(LexemType.Arrow))
                return null;

            node.Body.LoadFrom(Ensure(ParseBlock, ParserMessages.FunctionBodyExpected));
            return node;
        }

        #endregion

        #region Headers

        /// <summary>
        /// if_header                                   = "if" line_expr "then"
        /// </summary>
        private IfNode ParseIfHeader()
        {
            if (!Check(LexemType.If))
                return null;

            var node = new IfNode();
            node.Condition = Ensure(ParseLineExpr, ParserMessages.ConditionExpected);
            Ensure(LexemType.Then, ParserMessages.SymbolExpected, "then");

            return node;
        }

        /// <summary>
        /// while_header                                = "while" line_expr "do"
        /// </summary>
        private WhileNode ParseWhileHeader()
        {
            if (!Check(LexemType.While))
                return null;

            var node = new WhileNode();
            node.Condition = Ensure(ParseLineExpr, ParserMessages.ConditionExpected);
            Ensure(LexemType.Do, ParserMessages.SymbolExpected, "do");

            return node;
        }

        /// <summary>
        /// for_header                                  = "for" identifier "in" line_expr "do"
        /// </summary>
        private ForeachNode ParseForHeader()
        {
            if (!Check(LexemType.For))
                return null;

            var node = new ForeachNode();
            var varName = Ensure(LexemType.Identifier, ParserMessages.VarIdentifierExpected);
            node.VariableName = varName.Value;
            node.VariableLocation = varName;
            Ensure(LexemType.In, ParserMessages.SymbolExpected, "in");

            var iter = Ensure(ParseLineExpr, ParserMessages.SequenceExpected);

            // 'for i in 1..5' is the loop over the numbers between two ends, not a loop over a
            // range value: the header knows both of its ends already, and telling it so is what
            // keeps a descending range, and a range of longs, working as they always have. A range
            // the header cannot take apart - one bound left out, or a value that arrives from
            // elsewhere - is left to the loop to make sense of.
            var range = iter as RangeNode;
            if (range != null && range.Start != null && range.End != null)
            {
                node.RangeStart = range.Start;
                node.RangeEnd = range.End;
            }
            else
            {
                node.IterableExpression = iter;
            }

            Ensure(LexemType.Do, ParserMessages.SymbolExpected, "do");
            return node;
        }

        /// <summary>
        /// using_header                                = "using" [ identifier "=" ] line_expr "do"
        /// </summary>
        private UsingNode ParseUsingHeader()
        {
            if (!Check(LexemType.Using))
                return null;

            var node = new UsingNode();
            if (Peek(LexemType.Identifier, LexemType.Assign))
            {
                node.VariableName = GetValue();
                Skip();
            }

            node.Expression = Ensure(ParseLineExpr, ParserMessages.ExpressionExpected);
            Ensure(LexemType.Do, ParserMessages.SymbolExpected, "do");

            return node;
        }

        /// <summary>
        /// with_header                                 = "with" with_arg ( "do" | "get" )
        /// with_arg                                    = "type" type | line_expr
        ///
        /// "get" is a contextual keyword: an ordinary identifier everywhere except after the
        /// argument of a 'with'. The argument is an expression, and an expression takes every name
        /// that follows it for an argument of a call, so the word has to end the expression rather
        /// than be looked for once the expression is over.
        /// </summary>
        private WithNode ParseWithHeader()
        {
            if (!Check(LexemType.With))
                return null;

            var node = new WithNode();

            if (Check(LexemType.Type))
            {
                node.StaticType = Ensure(ParseType, ParserMessages.WithTypeExpected);
            }
            else
            {
                var outer = _withHeaderDepth;
                _withHeaderDepth++;

                try
                {
                    node.Expression = Ensure(ParseLineExpr, ParserMessages.WithArgumentExpected);
                }
                finally
                {
                    _withHeaderDepth = outer;
                }
            }

            if (PeekContextualKeyword(WithGetKeyword))
            {
                Skip();
                node.ReturnsBody = true;
            }
            else if (!Check(LexemType.Do))
            {
                Error(ParserMessages.WithKeywordExpected);
            }

            return node;
        }

        #endregion

        #region Block initializers

        /// <summary>
        /// new_block_expr                              = "new" new_tuple_block | new_array_block | new_list_block | new_dict_block | new_object_block
        /// </summary>
        private NodeBase ParseNewBlockExpr()
        {
            if (!Check(LexemType.New))
                return null;

            return Attempt(ParseNewTupleBlock)
                   ?? Attempt(ParseNewListBlock)
                   ?? Attempt(ParseNewMultiDimArray)
                   ?? Attempt(ParseNewArrayBlock)
                   ?? Attempt(ParseNewDictBlock)
                   ?? Attempt(ParseNewObjectBlock) as NodeBase;
        }

        /// <summary>
        /// new_tuple_block                             = "(" init_expr_block ")"
        /// </summary>
        private NewTupleNode ParseNewTupleBlock()
        {
            if (!Check(LexemType.ParenOpen))
                return null;

            var node = new NewTupleNode();
            node.Expressions = ParseInitExprBlock().ToList();
            if (node.Expressions.Count == 0)
                return null;

            Ensure(LexemType.ParenClose, ParserMessages.SymbolExpected, ')');

            return node;
        }

        /// <summary>
        /// new_list_block                              = "[" "[" init_expr_block "]" "]"
        /// </summary>
        private NewListNode ParseNewListBlock()
        {
            if (!Peek(LexemType.SquareOpen, LexemType.SquareOpen))
                return null;

            Skip(2);

            var node = new NewListNode();
            node.Expressions = ParseInitExprBlock().ToList();
            if (node.Expressions.Count == 0)
                return null;

            if (!Peek(LexemType.SquareClose, LexemType.SquareClose))
                Error(ParserMessages.SymbolExpected, "]]");

            Skip(2);

            return node;
        }

        /// <summary>
        /// new_array_block                             = "[" init_expr_block "]"
        /// </summary>
        private NewArrayNode ParseNewArrayBlock()
        {
            if (!Check(LexemType.SquareOpen))
                return null;

            var node = new NewArrayNode();
            node.Expressions = ParseInitExprBlock().ToList();
            if (node.Expressions.Count == 0)
                return null;

            Ensure(LexemType.SquareClose, ParserMessages.SymbolExpected, "]");

            return node;
        }

        /// <summary>
        /// new_dict_block                              = "{" init_dict_expr_block "}"
        /// </summary>
        private NewDictionaryNode ParseNewDictBlock()
        {
            if (!Check(LexemType.CurlyOpen))
                return null;

            var node = new NewDictionaryNode();
            node.Expressions = ParseInitExprDictBlock().ToList();
            if (node.Expressions.Count == 0)
                return null;

            Ensure(LexemType.CurlyClose, ParserMessages.SymbolExpected, "}");

            return node;
        }

        /// <summary>
        /// init_expr                                   = lambda_line_expr | line_expr
        ///
        /// The separators and the closing bracket delimit an item on their own, so a lambda needs
        /// no parentheses here.
        /// </summary>
        private NodeBase ParseInitExpr()
        {
            return Attempt(ParseLambdaLineExpr)
                   ?? Attempt(ParseLineExpr);
        }

        /// <summary>
        /// init_expr_block                             = INDENT init_expr { NL init_expr } DEDENT
        /// </summary>
        private IEnumerable<NodeBase> ParseInitExprBlock()
        {
            if (Peek(LexemType.NewLine))
                Error(ParserMessages.InitializerIndentExprected);

            if (!Check(LexemType.Indent))
                yield break;

            yield return Ensure(ParseInitExpr, ParserMessages.InitExpressionExpected);

            while (!Check(LexemType.Dedent))
            {
                if (PeekAny(LexemType.CurlyClose, LexemType.SquareClose, LexemType.ParenClose))
                    Error(ParserMessages.ClosingBraceNewLine);

                Ensure(LexemType.NewLine, ParserMessages.InitExpressionSeparatorExpected);
                yield return Ensure(ParseInitExpr, ParserMessages.InitExpressionExpected);
            }
        }

        /// <summary>
        /// init_expr_dict_block                        = INDENT init_dict_expr { NL init_dict_expr } DEDENT
        /// </summary>
        private IEnumerable<KeyValuePair<NodeBase, NodeBase>> ParseInitExprDictBlock()
        {
            if (!Check(LexemType.Indent))
                yield break;

            yield return ParseInitDictExpr();

            while (!Check(LexemType.Dedent))
            {
                Ensure(LexemType.NewLine, ParserMessages.InitExpressionSeparatorExpected);
                yield return ParseInitDictExpr();
            }
        }

        /// <summary>
        /// init_dict_expr                              = line_expr "=>" init_expr
        /// </summary>
        private KeyValuePair<NodeBase, NodeBase> ParseInitDictExpr()
        {
            var key = Ensure(ParseLineExpr, ParserMessages.DictionaryKeyExpected);
            Ensure(LexemType.FatArrow, ParserMessages.SymbolExpected, "=>");
            var value = Ensure(ParseInitExpr, ParserMessages.DictionaryValueExpected);

            return new KeyValuePair<NodeBase, NodeBase>(key, value);
        }

        /// <summary>
        /// new_object_block                            = type invoke_block_args
        /// </summary>
        private NewObjectNode ParseNewObjectBlock()
        {
            var type = Attempt(ParseType);
            if (type == null)
                return null;

            var args = ParseInvokeBlockArgs().ToList();
            if (args.Count == 0)
                return null;

            var node = new NewObjectNode();
            node.TypeSignature = type;
            node.Arguments = args;
            return node;
        }

        #endregion

        #region Block invocations

        /// <summary>
        /// invoke_block_expr                           = line_expr [ INDENT invoke_pass { NL invoke_pass } DEDENT ]
        /// </summary>
        private NodeBase ParseInvokeBlockExpr()
        {
            var expr = Attempt(ParseLineExpr);
            if (expr == null)
                return null;

            if (!Check(LexemType.Indent))
                return null;

            var pass = Attempt(ParseInvokePass);
            if (pass == null)
                return null;

            (pass.Expression as GetMemberNode).Expression = expr;
            expr = pass;

            while (!Check(LexemType.Dedent))
            {
                Ensure(LexemType.NewLine, ParserMessages.InvokePassSeparatorExpected);
                pass = Attempt(ParseInvokePass);
                if (pass == null)
                    return expr;

                (pass.Expression as GetMemberNode).Expression = expr;
                expr = pass;
            }

            return expr;
        }

        /// <summary>
        /// 
        /// </summary>
        /// <returns></returns>
        private NodeBase ParseInvokeBlockPassExpr()
        {
            var expr = Attempt(ParseLineExpr);
            if (expr == null)
                return null;

            var args = ParseInvokeBlockArgs().ToList();
            if (args.Count == 0)
                return null;

            return MakeInvocation(expr, args);
        }

        /// <summary>
        /// invoke_pass                                 = "|>" identifier [ type_args ] ( invoke_block_args | invoke_line_args )
        /// </summary>
        private InvocationNode ParseInvokePass()
        {
            if (!Check(LexemType.PassRight))
                return null;

            var getter = new GetMemberNode();
            var invoker = new InvocationNode {Expression = getter};

            getter.MemberName = Ensure(LexemType.Identifier, ParserMessages.MemberNameExpected).Value;

            var hints = Attempt(ParseTypeArgs);
            if (hints != null)
                getter.TypeHints = hints;

            var lambda = Attempt(ParseLambdaLineExpr);
            if (lambda != null)
            {
                invoker.Arguments = new List<NodeBase> {lambda};
            }
            else
            {
                invoker.Arguments = ParseInvokeBlockArgs().ToList();
                if (invoker.Arguments.Count == 0)
                    invoker.Arguments = ParseInvokeLineArgs().ToList();

                if (invoker.Arguments.Count == 0)
                    Error(ParserMessages.ArgumentsExpected);
            }

            return invoker;
        }

        /// <summary>
        /// invoke_block_args                           = INDENT invoke_block_arg { NL invoke_block_arg } DEDENT
        /// </summary>
        private IEnumerable<NodeBase> ParseInvokeBlockArgs()
        {
            if (!Check(LexemType.Indent))
                yield break;

            var node = Attempt(ParseInvokeBlockArg);
            if (node == null)
                yield break;

            yield return node;

            while (!Check(LexemType.Dedent))
            {
                if (!IsStmtSeparator())
                    Error("Argument passes must be separated by newlines!");

                node = Attempt(ParseInvokeBlockArg);
                if (node == null)
                    yield break;

                yield return node;
            }
        }

        /// <summary>
        /// invoke_block_arg                            = "<|" ( ref_arg | expr )
        /// </summary>
        private NodeBase ParseInvokeBlockArg()
        {
            if (!Check(LexemType.PassLeft))
                return null;

            return Attempt(ParseRefArg)
                   ?? Ensure(ParseExpr, ParserMessages.ExpressionExpected);
        }

        /// <summary>
        /// invoke_line_args                            = { invoke_line_arg }
        /// </summary>
        private IEnumerable<NodeBase> ParseInvokeLineArgs()
        {
            while (true)
            {
                var curr = Attempt(ParseInvokeLineArg);
                if (curr == null)
                    yield break;

                yield return curr;
            }
        }

        /// <summary>
        /// invoke_line_arg                             = ref_arg | get_expr
        /// </summary>
        private NodeBase ParseInvokeLineArg()
        {
            return Attempt(ParseRefArg)
                   ?? Attempt(ParseGetExpr);
        }

        /// <summary>
        /// ref_arg                                     = "ref" lvalue_expr | "(" "ref" lvalue_expr ")"
        /// </summary>
        private NodeBase ParseRefArg()
        {
            var paren = Check(LexemType.ParenOpen);

            if (!Check(LexemType.Ref))
                return null;

            var node = Ensure(ParseLvalueExpr, ParserMessages.RefLvalueExpected);

            // there is no address to take when the receiver of a null-safe accessor is null
            EnsureNoNullSafeAccessor(node);

            (node as IPointerProvider).RefArgumentRequired = true;

            if (paren)
                Ensure(LexemType.ParenClose, ParserMessages.SymbolExpected, ')');

            return node;
        }

        #endregion

        #region Pattern matching

        /// <summary>
        /// match_block                                 = "match" line_expr "with" INDENT { match_stmt } DEDENT
        /// </summary>
        private MatchNode ParseMatchBlock()
        {
            if (!Check(LexemType.Match))
                return null;

            var node = new MatchNode {Expression = Ensure(ParseLineExpr, ParserMessages.MatchExpressionExpected)};

            Ensure(LexemType.With, ParserMessages.SymbolExpected, "with");
            Ensure(LexemType.Indent, ParserMessages.MatchIndentExpected);

            node.MatchStatements.Add(Ensure(ParseMatchStmt, ParserMessages.SymbolExpected, "case"));

            while (!Check(LexemType.Dedent))
            {
                // a case whose body is a block has already been closed by that block's dedent, and
                // there is no newline left over for the next case to be separated by
                if (!IsStmtSeparator())
                    Error(ParserMessages.NewlineSeparatorExpected);

                node.MatchStatements.Add(Ensure(ParseMatchStmt, ParserMessages.SymbolExpected, "case"));
            }

            return node;
        }

        /// <summary>
        /// match_stmt                                  = "case" match_rules [ "when" line_expr ] "then" block
        /// </summary>
        private MatchStatementNode ParseMatchStmt()
        {
            Ensure(LexemType.Case, ParserMessages.SymbolExpected, "case");

            var node = new MatchStatementNode {MatchRules = ParseMatchRules().ToList()};

            if (Check(LexemType.When))
                node.Condition = Ensure(ParseLineExpr, ParserMessages.WhenGuardExpressionExpected);

            Ensure(LexemType.Then, ParserMessages.SymbolExpected, "then");

            node.Expression = Ensure(ParseBlock, ParserMessages.CodeBlockExpected);

            return node;
        }

        /// <summary>
        /// match_rules                                 = match_rule { [ NL ] "|" match_rule }
        /// </summary>
        private IEnumerable<MatchRuleBase> ParseMatchRules()
        {
            yield return Ensure(ParseMatchRule, ParserMessages.MatchRuleExpected);

            while (true)
            {
                Check(LexemType.NewLine);
                if (!Check(LexemType.BitOr))
                    yield break;

                yield return Ensure(ParseMatchRule, ParserMessages.MatchRuleExpected);
            }
        }

        /// <summary>
        /// match_rule                                  = rule_generic [ rule_keyvalue ]
        /// </summary>
        private MatchRuleBase ParseMatchRule()
        {
            var rule = ParseRuleGeneric();
            var keyValue = Attempt(ParseRuleKeyValue);

            if (keyValue == null)
                return rule;

            keyValue.KeyRule = rule;
            return keyValue;
        }

        #endregion

        #region Match rules

        /// <summary>
        /// rule_generic                                = rule_tuple | rule_array | rule_regex | rule_record | rule_type | rule_range | rule_literal | rule_name
        /// </summary>
        private MatchRuleBase ParseRuleGeneric()
        {
            return Attempt(ParseRuleTuple)
                   ?? Attempt(ParseRuleArray)
                   ?? Attempt(ParseRegex)
                   ?? Attempt(ParseRuleRecord)
                   ?? Attempt(ParseRuleType)
                   ?? Attempt(ParseRuleRange)
                   ?? Attempt(ParseRuleLiteral)
                   ?? Attempt(ParseRuleName) as MatchRuleBase;
        }

        /// <summary>
        /// rule_tuple                                  = "(" match_rule { ";" match_rule } ")"
        /// </summary>
        private MatchTupleRule ParseRuleTuple()
        {
            if (!Check(LexemType.ParenOpen))
                return null;

            var node = new MatchTupleRule();
            node.ElementRules.Add(Ensure(ParseMatchRule, ParserMessages.MatchRuleExpected));
            while (Check(LexemType.Semicolon))
                node.ElementRules.Add(Ensure(ParseMatchRule, ParserMessages.MatchRuleExpected));

            Ensure(LexemType.ParenClose, ParserMessages.SymbolExpected, ")");

            return node;
        }

        /// <summary>
        /// rule_array                                  = "[" [ rule_array_item { ";" rule_array_item } ] "]"
        /// </summary>
        private MatchRuleBase ParseRuleArray()
        {
            if (!Check(LexemType.SquareOpen))
                return null;

            var node = new MatchArrayRule();
            if (!Check(LexemType.SquareClose))
            {
                node.ElementRules.Add(Ensure(ParseRuleArrayItem, ParserMessages.MatchRuleExpected));

                while (Check(LexemType.Semicolon))
                    node.ElementRules.Add(Ensure(ParseRuleArrayItem, ParserMessages.MatchRuleExpected));

                Ensure(LexemType.SquareClose, ParserMessages.SymbolExpected, "]");
            }

            return node;
        }

        /// <summary>
        /// rule_regex                                 = regex
        /// </summary>
        private MatchRegexNode ParseRegex()
        {
            if (!Peek(LexemType.Regex))
                return null;

            RegexLiteral.Split(GetValue(), out var value, out var mods);
            return new MatchRegexNode {Value = value, Modifiers = mods};
        }

        /// <summary>
        /// rule_array_item                             = rule_subsequence | match_rule
        /// </summary>
        private MatchRuleBase ParseRuleArrayItem()
        {
            return Attempt(ParseRuleSubsequence)
                   ?? Attempt(ParseMatchRule);
        }

        /// <summary>
        /// rule_record                                 = identifier "(" rule_record_var { ";" rule_record_var } ")"
        /// </summary>
        private MatchRecordRule ParseRuleRecord()
        {
            if (!Peek(LexemType.Identifier, LexemType.ParenOpen))
                return null;

            var identifier = ParseType();
            Skip();

            var node = new MatchRecordRule {Identifier = identifier};
            node.FieldRules.Add(Ensure(ParseRuleRecordVar, ParserMessages.MatchRuleExpected));
            while (Check(LexemType.Semicolon))
                node.FieldRules.Add(Ensure(ParseRuleRecordVar, ParserMessages.MatchRuleExpected));

            Ensure(LexemType.ParenClose, ParserMessages.SymbolExpected, ")");

            return node;
        }

        /// <summary>
        /// rule_record_var                             = identifier "=" match_rule
        /// </summary>
        private MatchRecordField ParseRuleRecordVar()
        {
            if (!Peek(LexemType.Identifier, LexemType.Assign))
                return null;

            var identifier = ParseType();
            Skip();

            return new MatchRecordField
            {
                Name = identifier,
                Rule = Ensure(ParseMatchRule, ParserMessages.MatchRuleExpected)
            };
        }

        /// <summary>
        /// rule_type                                   = identifier "of" match_rule
        /// </summary>
        private MatchTypeRule ParseRuleType()
        {
            if (!Peek(LexemType.Identifier, LexemType.Of))
                return null;

            var identifier = ParseType();
            Skip();

            return new MatchTypeRule
            {
                Identifier = identifier,
                LabelRule = Ensure(ParseMatchRule, ParserMessages.MatchRuleExpected)
            };
        }

        /// <summary>
        /// rule_range                                  = rule_literal ".." rule_literal
        /// </summary>
        private MatchRangeRule ParseRuleRange()
        {
            var start = Attempt(ParseRuleLiteral);
            if (start == null)
                return null;

            if (!Check(LexemType.DoubleDot))
                return null;

            return new MatchRangeRule
            {
                RangeStartRule = start,
                RangeEndRule = Ensure(ParseRuleLiteral, ParserMessages.MatchRuleExpected)
            };
        }

        /// <summary>
        /// rule_literal                                = literal
        /// </summary>
        private MatchLiteralRule ParseRuleLiteral()
        {
            var literal = Attempt(ParseLiteral);
            if (literal == null)
                return null;

            return new MatchLiteralRule {Literal = (ILiteralNode) literal};
        }

        /// <summary>
        /// rule_name                                   = identifier [ ":" type ]
        /// </summary>
        private MatchNameRule ParseRuleName()
        {
            if (!Peek(LexemType.Identifier))
                return null;

            var node = new MatchNameRule {Name = GetValue()};
            if (Check(LexemType.Colon))
                node.Type = Ensure(ParseType, ParserMessages.TypeSignatureExpected);

            return node;
        }

        /// <summary>
        /// rule_subsequence                            = "..." identifier
        /// </summary>
        private MatchNameRule ParseRuleSubsequence()
        {
            if (!Check(LexemType.Ellipsis))
                return null;

            return new MatchNameRule
            {
                Name = GetValue(),
                IsArraySubsequence = true
            };
        }

        /// <summary>
        /// rule_keyvalue                               = "=>" rule_generic
        /// </summary>
        private MatchKeyValueRule ParseRuleKeyValue()
        {
            if (!Check(LexemType.FatArrow))
                return null;

            // key is substituted in match_rule
            return new MatchKeyValueRule {ValueRule = Ensure(ParseRuleGeneric, ParserMessages.MatchRuleExpected)};
        }

        #endregion

        #region Line expressions

        /// <summary>
        /// line_stmt                                   = set_stmt | line_expr
        /// </summary>
        private NodeBase ParseLineStmt()
        {
            return Attempt(ParseSetStmt)
                   ?? Attempt(ParseLineExpr);
        }

        /// <summary>
        /// line_expr                                   = await_expr | if_line | while_line | for_line | using_line | with_line | throw_stmt | new_object_line | typeop_expr | line_range_expr
        /// </summary>
        private NodeBase ParseLineExpr()
        {
            return Attempt(ParseAwaitExpr)
                   ?? Attempt(ParseIfLine)
                   ?? Attempt(ParseWhileLine)
                   ?? Attempt(ParseForLine)
                   ?? Attempt(ParseUsingLine)
                   ?? Attempt(ParseWithLine)
                   ?? Attempt(ParseThrowStmt)
                   ?? Attempt(ParseNewObjectExpr)
                   ?? Attempt(ParseTypeopExpr)
                   ?? Attempt(ParseLineRangeExpr);
        }

        /// <summary>
        /// line_range_expr                             = [ line_typecheck_expr ] ".." [ line_typecheck_expr ] | line_typecheck_expr
        ///
        /// The range binds looser than every operator, as it does in C#: 'a+1..b-1' is the one
        /// range between the two sums rather than a sum of a range.
        /// </summary>
        private NodeBase ParseLineRangeExpr()
        {
            if (Check(LexemType.DoubleDot))
                return new RangeNode {End = Attempt(ParseLineTypecheckExpr)};

            var start = Attempt(ParseLineTypecheckExpr);
            if (start == null)
                return null;

            if (!Check(LexemType.DoubleDot))
                return start;

            return new RangeNode {Start = start, End = Attempt(ParseLineTypecheckExpr)};
        }

        /// <summary>
        /// typeop_expr                                 = default_expr | typeof_expr
        /// </summary>
        private NodeBase ParseTypeopExpr()
        {
            return Attempt(ParseDefaultExpr)
                   ?? Attempt(ParseTypeofExpr) as NodeBase;
        }

        /// <summary>
        /// default_expr                                = "default" type
        /// </summary>
        private DefaultOperatorNode ParseDefaultExpr()
        {
            if (!Check(LexemType.Default))
                return null;

            return new DefaultOperatorNode {TypeSignature = Ensure(ParseType, ParserMessages.TypeSignatureExpected)};
        }

        /// <summary>
        /// typeof_expr                                 = "typeof" type
        /// </summary>
        private TypeofOperatorNode ParseTypeofExpr()
        {
            if (!Check(LexemType.Typeof))
                return null;

            return new TypeofOperatorNode {TypeSignature = Ensure(ParseType, ParserMessages.TypeSignatureExpected)};
        }

        /// <summary>
        /// line_typecheck_expr                         = line_op_expr [ typecheck_op_expr ]
        /// </summary>
        private NodeBase ParseLineTypecheckExpr()
        {
            var node = Attempt(ParseLineOpExpr);
            if (node == null)
                return null;

            var typeop = Attempt(ParseTypecheckOpExpr);

            var cast = typeop as CastOperatorNode;
            if (cast != null)
            {
                cast.Expression = node;
                return cast;
            }

            var check = typeop as IsOperatorNode;
            if (check != null)
            {
                check.Expression = node;
                return check;
            }

            return node;
        }

        /// <summary>
        /// line_op_expr                                = [ unary_op ] line_base_expr { binary_op line_base_expr }
        /// </summary>
        private NodeBase ParseLineOpExpr()
        {
            // parser magic
            return ProcessOperator(ParseLineBaseExpr);
        }

        /// <summary>
        /// typecheck_op_expr                           = "as" type | "is" type
        /// </summary>
        private NodeBase ParseTypecheckOpExpr()
        {
            if (Check(LexemType.Is))
                return new IsOperatorNode {TypeSignature = Ensure(ParseType, ParserMessages.TypeSignatureExpected)};

            if (Check(LexemType.As))
                return new CastOperatorNode {TypeSignature = Ensure(ParseType, ParserMessages.TypeSignatureExpected)};

            return null;
        }

        /// <summary>
        /// line_base_expr                              = index_from_end_expr | line_invoke_base_expr | get_expr
        /// </summary>
        private NodeBase ParseLineBaseExpr()
        {
            return Attempt(ParseIndexFromEndExpr)
                   ?? Attempt(ParseLineInvokeBaseExpr)
                   ?? Attempt(ParseGetExpr);
        }

        /// <summary>
        /// index_from_end_expr                         = "^" get_expr
        ///
        /// The same lexem spells bitwise xor, and the two never compete: an operand is parsed here
        /// only once the binary operator that could have consumed the lexem has looked at it and
        /// found it at the start of an operand rather than between two of them.
        /// </summary>
        private IndexFromEndNode ParseIndexFromEndExpr()
        {
            if (!Check(LexemType.BitXor))
                return null;

            return new IndexFromEndNode {Operand = Ensure(ParseGetExpr, ParserMessages.ExpressionExpected)};
        }

        /// <summary>
        /// line_invoke_base_expr                       = get_expr [ invoke_line_args ]
        /// </summary>
        private NodeBase ParseLineInvokeBaseExpr()
        {
            var expr = Attempt(ParseGetExpr);
            if (expr == null)
                return null;

            var args = ParseInvokeLineArgs().ToList();
            if (args.Count == 0)
                return expr;

            return MakeInvocation(expr, args);
        }


        /// <summary>
        /// atom                                        = interpolated_string | literal | get_id_expr | get_stmbr_expr | new_collection_expr | paren_expr
        /// </summary>
        private NodeBase ParseAtom()
        {
            return Attempt(ParseInterpolatedString)
                   ?? Attempt(ParseLiteral)
                   ?? Attempt(ParseGetStmbrExpr)
                   ?? Attempt(ParseGetIdExpr)
                   ?? Attempt(ParseNewCollectionExpr)
                   ?? Attempt(ParseParenExpr);
        }

        /// <summary>
        /// paren_expr                                  = "(" ( lambda_line_expr | line_expr ) ")"
        /// </summary>
        private NodeBase ParseParenExpr()
        {
            if (!Check(LexemType.ParenOpen))
                return null;

            var expr = Attempt(ParseLambdaLineExpr)
                       ?? Ensure(ParseLineStmt, ParserMessages.ExpressionExpected);

            if (expr != null)
            {
                if (Peek(LexemType.Colon))
                    return null;

                Ensure(LexemType.ParenClose, ParserMessages.SymbolExpected, ')');
            }

            return expr;
        }

        /// <summary>
        /// lambda_line_expr                            = [ fun_args ] "->" line_expr
        /// </summary>
        private LambdaNode ParseLambdaLineExpr()
        {
            var node = new LambdaNode();
            node.Arguments = Attempt(() => ParseFunArgs()) ?? new List<FunctionArgument>();

            if (!Check(LexemType.Arrow))
                return null;

            node.Body.Add(Ensure(ParseLineStmt, ParserMessages.FunctionBodyExpected));
            return node;
        }

        #endregion

        #region Line control structures

        /// <summary>
        /// if_line                                     = if_header line_stmt [ "else" line_stmt ]
        /// </summary>
        private IfNode ParseIfLine()
        {
            var node = Attempt(ParseIfHeader);
            if (node == null)
                return null;

            node.TrueAction.Add(Ensure(ParseLineStmt, ParserMessages.ConditionExpressionExpected));
            if (Check(LexemType.Else))
                node.FalseAction = new CodeBlockNode {Ensure(ParseLineStmt, ParserMessages.ExpressionExpected)};

            return node;
        }

        /// <summary>
        /// while_line                                  = while_header line_stmt
        /// </summary>
        private WhileNode ParseWhileLine()
        {
            var node = Attempt(ParseWhileHeader);
            if (node == null)
                return null;

            node.Body.Add(Ensure(ParseLineStmt, ParserMessages.LoopExpressionExpected));
            return node;
        }

        /// <summary>
        /// for_line                                    = for_header line_stmt
        /// </summary>
        private ForeachNode ParseForLine()
        {
            var node = Attempt(ParseForHeader);
            if (node == null)
                return null;

            node.Body.Add(Ensure(ParseLineStmt, ParserMessages.LoopExpressionExpected));
            return node;
        }

        /// <summary>
        /// using_line                                  = using_header line_stmt
        /// </summary>
        private UsingNode ParseUsingLine()
        {
            var node = Attempt(ParseUsingHeader);
            if (node == null)
                return null;

            node.Body.Add(Ensure(ParseLineStmt, ParserMessages.UsingExpressionExpected));
            return node;
        }

        /// <summary>
        /// with_line                                   = with_header line_stmt
        /// </summary>
        private WithNode ParseWithLine()
        {
            var node = Attempt(ParseWithHeader);
            if (node == null)
                return null;

            var stmt = Ensure(ParseLineStmt, ParserMessages.WithBodyExpected);

            // the block is the statement, and is where the statement is: an editor asks which
            // block a position belongs to, and a block without a location belongs to none
            node.Body = new CodeBlockNode {stmt};
            node.Body.StartLocation = stmt.StartLocation;
            node.Body.EndLocation = stmt.EndLocation;

            return node;
        }

        /// <summary>
        /// await_expr                                  = "await" line_expr
        /// </summary>
        private AwaitNode ParseAwaitExpr()
        {
            if (!Check(LexemType.Await))
                return null;

            return new AwaitNode
            {
                Expression = Ensure(ParseLineExpr, ParserMessages.AwaitExpressionExpected)
            };
        }

        /// <summary>
        /// throw_stmt                                  = "throw" [ line_expr ]
        /// </summary>
        private ThrowNode ParseThrowStmt()
        {
            if (!Check(LexemType.Throw))
                return null;

            var node = new ThrowNode();
            node.Expression = Attempt(ParseLineExpr);
            return node;
        }

        #endregion

        #region Line initializers

        /// <summary>
        /// new_line_expr                               = "new" ( new_objarray_line | new_object_block )
        /// </summary>
        private NodeBase ParseNewObjectExpr()
        {
            if (!Check(LexemType.New))
                return null;

            return Attempt(ParseNewObjArrayLine)
                   ?? Attempt(ParseNewObjectLine) as NodeBase;
        }

        /// <summary>
        /// new_collection_expr                        = "new" ( new_tuple_line | new_list_line | new_array_line | new_dict_line )
        /// </summary>
        private NodeBase ParseNewCollectionExpr()
        {
            if (!Check(LexemType.New))
                return null;

            return Attempt(ParseNewTupleLine)
                   ?? Attempt(ParseNewListLine)
                   ?? Attempt(ParseNewMultiDimArray)
                   ?? Attempt(ParseNewArrayLine)
                   ?? Attempt(ParseNewDictLine) as NodeBase;
        }

        /// <summary>
        /// new_tuple_line                             = "(" init_expr_line ")"
        /// </summary>
        private NewTupleNode ParseNewTupleLine()
        {
            // todo: revise grammar, possibly eliminating the unit literal
            if (Check(LexemType.Unit))
                Error(ParserMessages.TupleItem);

            if (!Check(LexemType.ParenOpen))
                return null;

            var node = new NewTupleNode();
            node.Expressions = ParseInitExprLine().ToList();

            if (node.Expressions.Count == 0)
                Error(ParserMessages.TupleItem);

            Ensure(LexemType.ParenClose, ParserMessages.SymbolExpected, ")");

            return node;
        }

        /// <summary>
        /// new_list_line                               = "[" "[" init_expr_block "]" "]"
        /// </summary>
        private NewListNode ParseNewListLine()
        {
            if (!Peek(LexemType.SquareOpen, LexemType.SquareOpen))
                return null;

            Skip(2);

            var node = new NewListNode();
            node.Expressions = ParseInitExprLine().ToList();

            if (node.Expressions.Count == 0)
                Error(ParserMessages.ListItem);

            if (!Peek(LexemType.SquareClose, LexemType.SquareClose))
                Error(ParserMessages.SymbolExpected, "]]");

            Skip(2);

            return node;
        }

        /// <summary>
        /// new_array_line                              = "[" init_expr_block "]"
        /// </summary>
        private NewArrayNode ParseNewArrayLine()
        {
            if (!Check(LexemType.SquareOpen))
                return null;

            var node = new NewArrayNode();
            node.Expressions = ParseInitExprLine().ToList();

            if (node.Expressions.Count == 0)
                Error(ParserMessages.ArrayItem);

            Ensure(LexemType.SquareClose, ParserMessages.SymbolExpected, "]");

            return node;
        }


        /// <summary>
        /// new_mdarray                                 = "@[" mdarray_items "]"
        ///
        /// Both the single-line and the indented form are parsed here, and either may be nested
        /// inside the other: what distinguishes them is only how the items of a row are separated.
        /// </summary>
        private NewMultiDimArrayNode ParseNewMultiDimArray()
        {
            if (!Check(LexemType.MultiDimSquareOpen))
                return null;

            var node = new NewMultiDimArrayNode();
            node.Items = ParseMultiDimArrayRow();

            if (node.Items.Count == 0)
                Error(ParserMessages.ArrayItem);

            Ensure(LexemType.SquareClose, ParserMessages.SymbolExpected, "]");

            return node;
        }

        /// <summary>
        /// mdarray_items                               = mdarray_item { ";" mdarray_item }
        ///                                             | INDENT mdarray_item { NL mdarray_item } DEDENT
        /// </summary>
        private List<object> ParseMultiDimArrayRow()
        {
            var items = new List<object>();

            if (Check(LexemType.Indent))
            {
                items.Add(ParseMultiDimArrayItem());

                while (!Check(LexemType.Dedent))
                {
                    if (PeekAny(LexemType.CurlyClose, LexemType.SquareClose, LexemType.ParenClose))
                        Error(ParserMessages.ClosingBraceNewLine);

                    Ensure(LexemType.NewLine, ParserMessages.InitExpressionSeparatorExpected);
                    items.Add(ParseMultiDimArrayItem());
                }

                return items;
            }

            items.Add(ParseMultiDimArrayItem());

            while (Check(LexemType.Semicolon))
                items.Add(ParseMultiDimArrayItem());

            return items;
        }

        /// <summary>
        /// mdarray_item                                = "[" mdarray_items "]" | init_expr
        ///
        /// A bare "[" starts nothing else in an expression - a list or an array literal both need
        /// a "new" in front of them - so a row and an element are told apart by the bracket alone.
        /// </summary>
        private object ParseMultiDimArrayItem()
        {
            if (!Check(LexemType.SquareOpen))
                return Ensure(ParseInitExpr, ParserMessages.InitExpressionExpected);

            var nested = ParseMultiDimArrayRow();
            Ensure(LexemType.SquareClose, ParserMessages.SymbolExpected, "]");
            return nested;
        }

        /// <summary>
        /// new_dict_line                               = "{" init_dict_expr_block "}"
        /// </summary>
        private NewDictionaryNode ParseNewDictLine()
        {
            if (!Check(LexemType.CurlyOpen))
                return null;

            var node = new NewDictionaryNode();
            node.Expressions = ParseInitExprDictLine().ToList();

            if (node.Expressions.Count == 0)
                Error(ParserMessages.DictionaryItem);

            Ensure(LexemType.CurlyClose, ParserMessages.SymbolExpected, "}");

            return node;
        }

        /// <summary>
        /// init_expr_line                              = init_expr { ";" init_expr }
        /// </summary>
        private IEnumerable<NodeBase> ParseInitExprLine()
        {
            var node = Attempt(ParseInitExpr);
            if (node == null)
                yield break;

            yield return node;
            while (Check(LexemType.Semicolon))
                yield return Ensure(ParseInitExpr, ParserMessages.ExpressionExpected);
        }

        /// <summary>
        /// init_expr_dict_line                         = init_dict_expr { ";" init_dict_expr }
        /// </summary>
        private IEnumerable<KeyValuePair<NodeBase, NodeBase>> ParseInitExprDictLine()
        {
            if (Check(LexemType.CurlyClose))
                yield break;

            yield return ParseInitDictExpr();

            while (Check(LexemType.Semicolon))
                yield return ParseInitDictExpr();
        }

        /// <summary>
        /// new_objarray_line                          = type "[" line_expr { ";" line_expr } "]"
        /// </summary>
        private NewObjectArrayNode ParseNewObjArrayLine()
        {
            var type = Attempt(ParseType);
            if (type == null)
                return null;

            if (!Check(LexemType.SquareOpen))
                return null;

            var node = new NewObjectArrayNode();
            node.TypeSignature = type;
            node.Sizes = new List<NodeBase> {Ensure(ParseLineExpr, ParserMessages.ExpressionExpected)};

            // 'new int[2;3]': one length per dimension, and the rank follows from how many there are
            while (Check(LexemType.Semicolon))
                node.Sizes.Add(Ensure(ParseLineExpr, ParserMessages.ExpressionExpected));

            Ensure(LexemType.SquareClose, ParserMessages.SymbolExpected, "]");

            return node;
        }

        /// <summary>
        /// new_object_line                             = type invoke_line_args
        /// </summary>
        private NewObjectNode ParseNewObjectLine()
        {
            var type = Attempt(ParseType);
            if (type == null)
                return null;

            var args = ParseInvokeLineArgs().ToList();
            if (args.Count == 0)
                return null;

            var node = new NewObjectNode();
            node.TypeSignature = type;
            node.Arguments = args;
            return node;
        }

        #endregion

        #region Literals

        /// <summary>
        /// literal                                     = unit | null | bool | int | long | float | double | decimal | char | string
        /// </summary>
        private NodeBase ParseLiteral()
        {
            return Attempt(ParseUnit)
                   ?? Attempt(ParseNull)
                   ?? Attempt(ParseBool)
                   ?? Attempt(ParseInt)
                   ?? Attempt(ParseLong)
                   ?? Attempt(ParseFloat)
                   ?? Attempt(ParseDouble)
                   ?? Attempt(ParseDecimal)
                   ?? Attempt(ParseChar)
                   ?? Attempt(ParseString) as NodeBase;
        }

        private UnitNode ParseUnit()
        {
            return Check(LexemType.Unit) ? new UnitNode() : null;
        }

        private NullNode ParseNull()
        {
            return Check(LexemType.Null) ? new NullNode() : null;
        }

        private BooleanNode ParseBool()
        {
            if (Check(LexemType.True))
                return new BooleanNode(true);

            if (Check(LexemType.False))
                return new BooleanNode();

            return null;
        }

        private StringNode ParseString()
        {
            if (!Peek(LexemType.String))
                return null;

            return new StringNode(GetValue());
        }

        private IntNode ParseInt()
        {
            if (!Peek(LexemType.Int))
                return null;

            var value = GetValue();
            try
            {
                return new IntNode(int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture));
            }
            catch
            {
                Error(ParserMessages.InvalidInteger, value);
                return null;
            }
        }

        private LongNode ParseLong()
        {
            if (!Peek(LexemType.Long))
                return null;

            var value = GetValue();
            try
            {
                return new LongNode(long.Parse(value.Substring(0, value.Length - 1), NumberStyles.Integer, CultureInfo.InvariantCulture));
            }
            catch
            {
                Error(ParserMessages.InvalidLong, value);
                return null;
            }
        }

        private FloatNode ParseFloat()
        {
            if (!Peek(LexemType.Float))
                return null;

            var value = GetValue();
            try
            {
                return new FloatNode(float.Parse(value.Substring(0, value.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture));
            }
            catch
            {
                Error(ParserMessages.InvalidFloat, value);
                return null;
            }
        }

        private DoubleNode ParseDouble()
        {
            if (!Peek(LexemType.Double))
                return null;

            var value = GetValue();
            try
            {
                return new DoubleNode(double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture));
            }
            catch
            {
                Error(ParserMessages.InvalidDouble, value);
                return null;
            }
        }

        private DecimalNode ParseDecimal()
        {
            if (!Peek(LexemType.Decimal))
                return null;

            var value = GetValue();
            try
            {
                return new DecimalNode(decimal.Parse(value.Substring(0, value.Length - 1), NumberStyles.Float, CultureInfo.InvariantCulture));
            }
            catch
            {
                Error(ParserMessages.InvalidDecimal, value);
                return null;
            }
        }

        private CharNode ParseChar()
        {
            return Peek(LexemType.Char) ? new CharNode(GetValue()[0]) : null;
        }

        #endregion
    }
}
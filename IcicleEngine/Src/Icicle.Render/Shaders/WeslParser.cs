using System.Globalization;

namespace Icicle.Render.Shaders;

internal readonly record struct TokenRange(int Start, int End);

internal enum CondKind : byte
{
    None,
    If,
    Elif,
    Else,
}

internal readonly record struct CondGuard(
    CondKind Kind,
    BoolExpr? Expr,
    IReadOnlyList<TokenRange> StripAttrRanges)
{
    public static readonly CondGuard Empty = new(CondKind.None, null, []);
}

internal abstract class BoolExpr
{
    public abstract bool Evaluate(IReadOnlyDictionary<string, bool> conditions);

    public sealed class Literal(bool value) : BoolExpr
    {
        public override bool Evaluate(IReadOnlyDictionary<string, bool> conditions) => value;
    }

    public sealed class Ident(string name) : BoolExpr
    {
        public override bool Evaluate(IReadOnlyDictionary<string, bool> conditions) =>
            conditions.TryGetValue(name, out var value) && value;
    }

    public sealed class Not(BoolExpr operand) : BoolExpr
    {
        public override bool Evaluate(IReadOnlyDictionary<string, bool> conditions) =>
            !operand.Evaluate(conditions);
    }

    public sealed class And(BoolExpr left, BoolExpr right) : BoolExpr
    {
        public override bool Evaluate(IReadOnlyDictionary<string, bool> conditions) =>
            left.Evaluate(conditions) && right.Evaluate(conditions);
    }

    public sealed class Or(BoolExpr left, BoolExpr right) : BoolExpr
    {
        public override bool Evaluate(IReadOnlyDictionary<string, bool> conditions) =>
            left.Evaluate(conditions) || right.Evaluate(conditions);
    }
}

internal abstract class TopLevelItem(CondGuard guard, int startToken, int endToken)
{
    public CondGuard Guard { get; } = guard;
    public int StartToken { get; } = startToken;
    public int EndToken { get; } = endToken;
}

internal sealed class DirectiveNode(
    CondGuard guard,
    int startToken,
    int endToken,
    string keyword,
    IReadOnlyList<(string Key, string Text, int SrcStart)> entries)
    : TopLevelItem(guard, startToken, endToken)
{
    public string Keyword { get; } = keyword;
    public IReadOnlyList<(string Key, string Text, int SrcStart)> Entries { get; } = entries;
}

internal readonly record struct ImportEntry(string[] RawSegments, string LocalName);

internal sealed class ImportNode(
    CondGuard guard,
    int startToken,
    int endToken,
    IReadOnlyList<ImportEntry> entries)
    : TopLevelItem(guard, startToken, endToken)
{
    public IReadOnlyList<ImportEntry> Entries { get; } = entries;
}

internal enum DeclKind : byte
{
    Function,
    Struct,
    Var,
    Const,
    Override,
    Alias,
    ConstAssert,
}

internal sealed class StructMember(
    CondGuard guard,
    int startToken,
    int endToken,
    int typeStartToken,
    int typeEndToken,
    bool hasTrailingComma,
    IReadOnlyList<TokenRange> attrExprRanges)
{
    public CondGuard Guard { get; } = guard;
    public int StartToken { get; } = startToken;
    public int EndToken { get; } = endToken;
    public int TypeStartToken { get; } = typeStartToken;
    public int TypeEndToken { get; } = typeEndToken;
    public bool HasTrailingComma { get; } = hasTrailingComma;
    public IReadOnlyList<TokenRange> AttrExprRanges { get; } = attrExprRanges;
}

internal readonly record struct ParamNode(
    string Name,
    int TypeStartToken,
    int TypeEndToken,
    IReadOnlyList<TokenRange> AttrExprRanges);

internal sealed class BlockNode(int openBraceToken, int closeBraceToken, IReadOnlyList<StmtNode> statements)
{
    public int OpenBraceToken { get; } = openBraceToken;
    public int CloseBraceToken { get; } = closeBraceToken;
    public IReadOnlyList<StmtNode> Statements { get; } = statements;
}

internal abstract class StmtNode(CondGuard guard, int startToken, int endToken)
{
    public CondGuard Guard { get; } = guard;
    public int StartToken { get; } = startToken;
    public int EndToken { get; } = endToken;
}

internal sealed class BlockStmtNode(CondGuard guard, int startToken, int endToken, BlockNode block)
    : StmtNode(guard, startToken, endToken)
{
    public BlockNode Block { get; } = block;
}

internal sealed class VarDeclStmtNode(
    CondGuard guard,
    int startToken,
    int endToken,
    string? declaredName,
    int exprStartToken,
    int exprEndToken)
    : StmtNode(guard, startToken, endToken)
{
    public string? DeclaredName { get; } = declaredName;
    public int ExprStartToken { get; } = exprStartToken;
    public int ExprEndToken { get; } = exprEndToken;
}

internal readonly record struct IfBranch(int CondStart, int CondEnd, BlockNode Body);

internal sealed class IfStmtNode(CondGuard guard, int startToken, int endToken, IReadOnlyList<IfBranch> branches)
    : StmtNode(guard, startToken, endToken)
{
    public IReadOnlyList<IfBranch> Branches { get; } = branches;
}

internal sealed class ForStmtNode(
    CondGuard guard,
    int startToken,
    int endToken,
    string? initVarName,
    int initExprStart,
    int initExprEnd,
    int condStart,
    int condEnd,
    int updateStart,
    int updateEnd,
    BlockNode body)
    : StmtNode(guard, startToken, endToken)
{
    public string? InitVarName { get; } = initVarName;
    public int InitExprStart { get; } = initExprStart;
    public int InitExprEnd { get; } = initExprEnd;
    public int CondStart { get; } = condStart;
    public int CondEnd { get; } = condEnd;
    public int UpdateStart { get; } = updateStart;
    public int UpdateEnd { get; } = updateEnd;
    public BlockNode Body { get; } = body;
}

internal sealed class WhileStmtNode(
    CondGuard guard,
    int startToken,
    int endToken,
    int condStart,
    int condEnd,
    BlockNode body)
    : StmtNode(guard, startToken, endToken)
{
    public int CondStart { get; } = condStart;
    public int CondEnd { get; } = condEnd;
    public BlockNode Body { get; } = body;
}

internal sealed class LoopStmtNode(CondGuard guard, int startToken, int endToken, BlockNode body)
    : StmtNode(guard, startToken, endToken)
{
    public BlockNode Body { get; } = body;
}

internal sealed class SwitchClause(
    CondGuard guard,
    int startToken,
    int endToken,
    int selectorStart,
    int selectorEnd,
    BlockNode body)
{
    public CondGuard Guard { get; } = guard;
    public int StartToken { get; } = startToken;
    public int EndToken { get; } = endToken;
    public int SelectorStart { get; } = selectorStart;
    public int SelectorEnd { get; } = selectorEnd;
    public BlockNode Body { get; } = body;
}

internal sealed class SwitchStmtNode(
    CondGuard guard,
    int startToken,
    int endToken,
    int exprStart,
    int exprEnd,
    IReadOnlyList<SwitchClause> clauses)
    : StmtNode(guard, startToken, endToken)
{
    public int ExprStart { get; } = exprStart;
    public int ExprEnd { get; } = exprEnd;
    public IReadOnlyList<SwitchClause> Clauses { get; } = clauses;
}

internal sealed class SimpleStmtNode(CondGuard guard, int startToken, int endToken, int exprStart, int exprEnd)
    : StmtNode(guard, startToken, endToken)
{
    public int ExprStart { get; } = exprStart;
    public int ExprEnd { get; } = exprEnd;
}

internal sealed class TopLevelDecl : TopLevelItem
{
    public DeclKind Kind { get; }
    public string? Name { get; }
    public int NameToken { get; }
    public bool IsEntryPoint { get; }
    public IReadOnlyList<TokenRange> AttrExprRanges { get; }

    // Function fields
    public IReadOnlyList<ParamNode>? Params { get; init; }
    public int ReturnTypeStartToken { get; init; } = -1;
    public int ReturnTypeEndToken { get; init; } = -1;
    public IReadOnlyList<TokenRange>? ReturnAttrExprRanges { get; init; }
    public BlockNode? Body { get; init; }

    // Struct fields
    public IReadOnlyList<StructMember>? Members { get; init; }

    // Var / Const / Override / Alias / ConstAssert fields
    public int BodyStartToken { get; init; } = -1;
    public int BodyEndToken { get; init; } = -1;

    public TopLevelDecl(
        CondGuard guard,
        int startToken,
        int endToken,
        DeclKind kind,
        string? name,
        int nameToken,
        bool isEntryPoint,
        IReadOnlyList<TokenRange> attrExprRanges)
        : base(guard, startToken, endToken)
    {
        Kind = kind;
        Name = name;
        NameToken = nameToken;
        IsEntryPoint = isEntryPoint;
        AttrExprRanges = attrExprRanges;
    }
}

internal readonly record struct ResolvedConstant(string Name, string? Value);

internal sealed class ParsedModule(
    string modulePath,
    string libraryName,
    string[] packageRelSegments,
    string source,
    int[] lineStarts,
    WeslToken[] tokens,
    IReadOnlyDictionary<int, ResolvedConstant> constantRefs,
    IReadOnlyList<TopLevelItem> items,
    IReadOnlySet<string> allDeclaredNames)
{
    public string ModulePath { get; } = modulePath;
    public string LibraryName { get; } = libraryName;
    public string[] PackageRelSegments { get; } = packageRelSegments;
    public string Source { get; } = source;
    public int[] LineStarts { get; } = lineStarts;
    public WeslToken[] Tokens { get; } = tokens;
    public IReadOnlyDictionary<int, ResolvedConstant> ConstantRefs { get; } = constantRefs;
    public IReadOnlyList<TopLevelItem> Items { get; } = items;
    public IReadOnlySet<string> AllDeclaredNames { get; } = allDeclaredNames;
}

internal sealed class WeslParser
{
    internal const int MaxRecursionDepth = 128;

    private readonly string _modulePath;
    private readonly string _source;
    private readonly WeslToken[] _tokens;
    private int _pos;
    private int _depth;

    private void EnterDepth(int tokenIndex)
    {
        if (++_depth > MaxRecursionDepth)
            throw Error(tokenIndex, $"Maximum nesting depth ({MaxRecursionDepth}) exceeded.");
    }

    private void CheckDepth(int depth, int tokenIndex)
    {
        if (depth > MaxRecursionDepth)
            throw Error(tokenIndex, $"Maximum nesting depth ({MaxRecursionDepth}) exceeded.");
    }

    private WeslParser(string modulePath, string source, WeslToken[] tokens)
    {
        _modulePath = modulePath;
        _source = source;
        _tokens = tokens;
    }

    public static ParsedModule Parse(
        string modulePath,
        string libraryName,
        string[] packageRelSegments,
        string source,
        IReadOnlyDictionary<string, int>? constants)
    {
        var lineStarts = WeslLexer.ComputeLineStarts(source);
        var tokens = WeslLexer.Tokenize(source, modulePath);
        var constantRefs = ScanConstants(tokens, constants);
        var parser = new WeslParser(modulePath, source, tokens);
        var items = parser.ParseTopLevelItems(out var allDeclaredNames);
        return new ParsedModule(
            modulePath,
            libraryName,
            packageRelSegments,
            source,
            lineStarts,
            tokens,
            constantRefs,
            items,
            allDeclaredNames);
    }

    private static Dictionary<int, ResolvedConstant> ScanConstants(
        WeslToken[] tokens,
        IReadOnlyDictionary<string, int>? constants)
    {
        Dictionary<int, ResolvedConstant>? refs = null;
        for (var i = 0; i + 2 < tokens.Length; i++)
        {
            if (!tokens[i].IsIdent("constants") ||
                tokens[i + 1].Kind != TokenKind.ColonColon ||
                tokens[i + 2].Kind != TokenKind.Ident)
            {
                continue;
            }

            if (i > 0 && tokens[i - 1].Kind is TokenKind.Dot or TokenKind.At or TokenKind.ColonColon)
                continue;

            var name = tokens[i + 2].Text!;
            string? value = null;
            if (constants is not null && constants.TryGetValue(name, out var intVal))
                value = intVal.ToString(CultureInfo.InvariantCulture);

            refs ??= [];
            refs[i] = new ResolvedConstant(name, value);
        }

        return refs ?? EmptyConstants;
    }

    private static readonly Dictionary<int, ResolvedConstant> EmptyConstants = [];

    private List<TopLevelItem> ParseTopLevelItems(out HashSet<string> allDeclaredNames)
    {
        var items = new List<TopLevelItem>();
        allDeclaredNames = new HashSet<string>(StringComparer.Ordinal);

        while (_pos < _tokens.Length)
        {
            if (_tokens[_pos].Kind == TokenKind.Semicolon)
            {
                _pos++;
                continue;
            }

            var start = _pos;
            ParseAttributes(allowCond: true, out var guard, out var attrExprRanges, out var isEntryPoint);

            if (_pos >= _tokens.Length)
                throw Error(start, "Unexpected end of module after attribute.");

            var kw = _tokens[_pos];
            if (kw.Kind != TokenKind.Ident)
                throw Error(_pos, $"Expected top-level declaration, found '{kw.Slice(_source)}'.");

            switch (kw.Text)
            {
                case "import":
                    items.Add(ParseImport(guard, start));
                    break;
                case "enable":
                case "requires":
                    items.Add(ParseExtensionDirective(guard, start, kw.Text));
                    break;
                case "diagnostic":
                    items.Add(ParseDiagnosticDirective(guard, start));
                    break;
                case "fn":
                    var fn = ParseFunction(guard, start, isEntryPoint, attrExprRanges);
                    allDeclaredNames.Add(fn.Name!);
                    items.Add(fn);
                    break;
                case "struct":
                    var st = ParseStruct(guard, start, attrExprRanges);
                    allDeclaredNames.Add(st.Name!);
                    items.Add(st);
                    break;
                case "var":
                    var vr = ParseSimpleNamedDecl(guard, start, DeclKind.Var, allowTemplate: true, attrExprRanges);
                    allDeclaredNames.Add(vr.Name!);
                    items.Add(vr);
                    break;
                case "const":
                    var cn = ParseSimpleNamedDecl(guard, start, DeclKind.Const, allowTemplate: false, attrExprRanges);
                    allDeclaredNames.Add(cn.Name!);
                    items.Add(cn);
                    break;
                case "override":
                    var ov = ParseSimpleNamedDecl(guard, start, DeclKind.Override, allowTemplate: false, attrExprRanges);
                    allDeclaredNames.Add(ov.Name!);
                    items.Add(ov);
                    break;
                case "alias":
                    var al = ParseSimpleNamedDecl(guard, start, DeclKind.Alias, allowTemplate: false, attrExprRanges);
                    allDeclaredNames.Add(al.Name!);
                    items.Add(al);
                    break;
                case "const_assert":
                    _pos++;
                    var bodyStart = _pos;
                    ScanToSemicolon();
                    var bodyEnd = _pos;
                    Expect(TokenKind.Semicolon, "';'");
                    items.Add(new TopLevelDecl(
                        guard, start, _pos, DeclKind.ConstAssert, null, -1, false, attrExprRanges)
                    {
                        BodyStartToken = bodyStart,
                        BodyEndToken = bodyEnd,
                    });
                    break;
                default:
                    throw Error(_pos, $"Unsupported top-level keyword '{kw.Text}'.");
            }
        }

        return items;
    }

    private DirectiveNode ParseExtensionDirective(CondGuard guard, int start, string keyword)
    {
        var kwToken = _pos++;
        var entries = new List<(string Key, string Text, int SrcStart)>();
        while (_pos < _tokens.Length && _tokens[_pos].Kind != TokenKind.Semicolon)
        {
            var extTok = ExpectIdent("extension name");
            var ext = _tokens[extTok].Text!;
            var text = $"{keyword} {ext};";
            entries.Add((text, text, _tokens[kwToken].Start));
            if (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.Comma)
                _pos++;
        }
        Expect(TokenKind.Semicolon, "';'");
        return new DirectiveNode(guard, start, _pos, keyword, entries);
    }

    private DirectiveNode ParseDiagnosticDirective(CondGuard guard, int start)
    {
        var kwToken = _pos++;
        Expect(TokenKind.LParen, "'('");
        var keyParts = new List<string>();
        var depth = 1;
        while (_pos < _tokens.Length && depth > 0)
        {
            var tok = _tokens[_pos++];
            if (tok.Kind == TokenKind.LParen) CheckDepth(++depth, _pos - 1);
            else if (tok.Kind == TokenKind.RParen)
            {
                depth--;
                if (depth == 0) break;
            }
            keyParts.Add(tok.Text ?? _source[tok.Start..tok.End]);
        }
        if (depth != 0)
            throw Error(kwToken, "Unterminated diagnostic directive.");
        Expect(TokenKind.Semicolon, "';'");
        var raw = _source[_tokens[kwToken].Start.._tokens[_pos - 1].End];
        var key = $"diagnostic({string.Concat(keyParts)})";
        return new DirectiveNode(guard, start, _pos, "diagnostic", [(key, raw, _tokens[kwToken].Start)]);
    }

    private ImportNode ParseImport(CondGuard guard, int start)
    {
        _pos++; // consume 'import'
        var entries = new List<ImportEntry>();
        var prefix = new List<string>();
        ParseImportTree(prefix, entries);
        Expect(TokenKind.Semicolon, "';'");
        return new ImportNode(guard, start, _pos, entries);
    }

    private void ParseImportTree(List<string> prefix, List<ImportEntry> entries)
    {
        EnterDepth(_pos);
        try
        {
            var segIdx = ExpectIdent("import path segment");
            var seg = _tokens[segIdx].Text!;
            prefix.Add(seg);
            try
            {
                if (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.ColonColon)
                {
                    _pos++;
                    if (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.LBrace)
                    {
                        _pos++;
                        while (_pos < _tokens.Length && _tokens[_pos].Kind != TokenKind.RBrace)
                        {
                            ParseImportTree(prefix, entries);
                            if (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.Comma)
                                _pos++;
                            else
                                break;
                        }
                        Expect(TokenKind.RBrace, "'}'");
                    }
                    else
                    {
                        ParseImportTree(prefix, entries);
                    }
                }
                else if (_pos < _tokens.Length && _tokens[_pos].IsIdent("as"))
                {
                    _pos++;
                    var aliasIdx = ExpectIdent("import alias");
                    entries.Add(new ImportEntry([.. prefix], _tokens[aliasIdx].Text!));
                }
                else
                {
                    entries.Add(new ImportEntry([.. prefix], seg));
                }
            }
            finally
            {
                prefix.RemoveAt(prefix.Count - 1);
            }
        }
        finally
        {
            _depth--;
        }
    }

    private TopLevelDecl ParseFunction(
        CondGuard guard,
        int start,
        bool isEntryPoint,
        IReadOnlyList<TokenRange> attrExprRanges)
    {
        _pos++; // consume 'fn'
        var nameToken = ExpectIdent("function name");
        var name = _tokens[nameToken].Text!;

        Expect(TokenKind.LParen, "'('");
        var parameters = new List<ParamNode>();
        while (_pos < _tokens.Length && _tokens[_pos].Kind != TokenKind.RParen)
        {
            ParseAttributes(allowCond: false, out _, out var pAttrs, out _);
            var pNameTok = ExpectIdent("parameter name");
            Expect(TokenKind.Colon, "':'");
            var typeStart = _pos;
            var paren = 0;
            var bracket = 0;
            var angle = 0;
            while (_pos < _tokens.Length)
            {
                var k = _tokens[_pos].Kind;
                if (k == TokenKind.LParen) CheckDepth(++paren, _pos);
                else if (k == TokenKind.RParen)
                {
                    if (paren == 0 && bracket == 0 && angle == 0) break;
                    paren--;
                }
                else if (k == TokenKind.LBracket) CheckDepth(++bracket, _pos);
                else if (k == TokenKind.RBracket) bracket--;
                else if (k == TokenKind.LAngle && paren == 0 && bracket == 0) CheckDepth(++angle, _pos);
                else if (k == TokenKind.RAngle && paren == 0 && bracket == 0 && angle > 0) angle--;
                else if (k == TokenKind.Comma && paren == 0 && bracket == 0 && angle == 0) break;
                _pos++;
            }
            parameters.Add(new ParamNode(_tokens[pNameTok].Text!, typeStart, _pos, pAttrs));
            if (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.Comma)
                _pos++;
        }
        Expect(TokenKind.RParen, "')'");

        var retStart = -1;
        var retEnd = -1;
        IReadOnlyList<TokenRange>? retAttrs = null;
        if (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.Arrow)
        {
            _pos++;
            ParseAttributes(allowCond: false, out _, out retAttrs, out _);
            retStart = _pos;
            ScanToOpenBrace();
            retEnd = _pos;
        }
        else
        {
            SkipNonCondAttributes();
        }

        var body = ParseBlock();
        return new TopLevelDecl(guard, start, _pos, DeclKind.Function, name, nameToken, isEntryPoint, attrExprRanges)
        {
            Params = parameters,
            ReturnTypeStartToken = retStart,
            ReturnTypeEndToken = retEnd,
            ReturnAttrExprRanges = retAttrs,
            Body = body,
        };
    }

    private TopLevelDecl ParseStruct(CondGuard guard, int start, IReadOnlyList<TokenRange> attrExprRanges)
    {
        _pos++; // consume 'struct'
        var nameToken = ExpectIdent("struct name");
        var name = _tokens[nameToken].Text!;
        Expect(TokenKind.LBrace, "'{'");

        var members = new List<StructMember>();
        while (_pos < _tokens.Length && _tokens[_pos].Kind != TokenKind.RBrace)
        {
            var mStart = _pos;
            ParseAttributes(allowCond: true, out var mGuard, out var mAttrs, out _);
            ExpectIdent("struct member name");
            Expect(TokenKind.Colon, "':'");
            var typeStart = _pos;
            var paren = 0;
            var bracket = 0;
            var angle = 0;
            while (_pos < _tokens.Length)
            {
                var k = _tokens[_pos].Kind;
                if (k == TokenKind.LParen) CheckDepth(++paren, _pos);
                else if (k == TokenKind.RParen) paren--;
                else if (k == TokenKind.LBracket) CheckDepth(++bracket, _pos);
                else if (k == TokenKind.RBracket) bracket--;
                else if (k == TokenKind.LAngle && paren == 0 && bracket == 0) CheckDepth(++angle, _pos);
                else if (k == TokenKind.RAngle && paren == 0 && bracket == 0 && angle > 0) angle--;
                else if (paren == 0 && bracket == 0 && angle == 0)
                {
                    if (k is TokenKind.Comma or TokenKind.RBrace) break;
                    if (IsCondAttrAt(_pos)) break;
                }
                _pos++;
            }
            var typeEnd = _pos;
            var hasComma = false;
            if (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.Comma)
            {
                hasComma = true;
                _pos++;
            }
            members.Add(new StructMember(mGuard, mStart, _pos, typeStart, typeEnd, hasComma, mAttrs));
        }
        Expect(TokenKind.RBrace, "'}'");
        if (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.Semicolon)
            _pos++;

        return new TopLevelDecl(guard, start, _pos, DeclKind.Struct, name, nameToken, false, attrExprRanges)
        {
            Members = members,
        };
    }

    private TopLevelDecl ParseSimpleNamedDecl(
        CondGuard guard,
        int start,
        DeclKind kind,
        bool allowTemplate,
        IReadOnlyList<TokenRange> attrExprRanges)
    {
        _pos++; // consume keyword
        if (allowTemplate && _pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.LAngle)
            SkipAngleTemplate();
        var nameToken = ExpectIdent($"{kind} name");
        var name = _tokens[nameToken].Text!;
        var bodyStart = _pos;
        ScanToSemicolon();
        var bodyEnd = _pos;
        Expect(TokenKind.Semicolon, "';'");
        return new TopLevelDecl(guard, start, _pos, kind, name, nameToken, false, attrExprRanges)
        {
            BodyStartToken = bodyStart,
            BodyEndToken = bodyEnd,
        };
    }

    private BlockNode ParseBlock()
    {
        EnterDepth(_pos);
        try
        {
            var open = Expect(TokenKind.LBrace, "'{'");
            var stmts = new List<StmtNode>();
            while (_pos < _tokens.Length && _tokens[_pos].Kind != TokenKind.RBrace)
                stmts.Add(ParseStatement());
            var close = Expect(TokenKind.RBrace, "'}'");
            return new BlockNode(open, close, stmts);
        }
        finally
        {
            _depth--;
        }
    }

    private StmtNode ParseStatement()
    {
        var start = _pos;
        ParseAttributes(allowCond: true, out var guard, out _, out _);
        if (_pos >= _tokens.Length)
            throw Error(start, "Unexpected end of module inside block.");

        var tok = _tokens[_pos];
        if (tok.Kind == TokenKind.LBrace)
        {
            var block = ParseBlock();
            return new BlockStmtNode(guard, start, _pos, block);
        }

        if (tok.Kind == TokenKind.Semicolon)
        {
            var semi = _pos++;
            return new SimpleStmtNode(guard, start, _pos, semi, semi);
        }

        if (tok.Kind == TokenKind.Ident)
        {
            switch (tok.Text)
            {
                case "let":
                case "const":
                case "var":
                    return ParseVarDeclStmt(guard, start, tok.Text == "var");
                case "if":
                    return ParseIfStmt(guard, start);
                case "for":
                    return ParseForStmt(guard, start);
                case "while":
                    return ParseWhileStmt(guard, start);
                case "loop":
                    _pos++;
                    SkipNonCondAttributes();
                    var loopBody = ParseBlock();
                    return new LoopStmtNode(guard, start, _pos, loopBody);
                case "continuing" when _pos + 1 < _tokens.Length &&
                    _tokens[_pos + 1].Kind is TokenKind.LBrace or TokenKind.At:
                    _pos++;
                    SkipNonCondAttributes();
                    var contBody = ParseBlock();
                    return new BlockStmtNode(guard, start, _pos, contBody);
                case "switch":
                    return ParseSwitchStmt(guard, start);
            }
        }

        var exprStart = _pos;
        ScanToSemicolon();
        var exprEnd = _pos;
        Expect(TokenKind.Semicolon, "';'");
        return new SimpleStmtNode(guard, start, _pos, exprStart, exprEnd);
    }

    private VarDeclStmtNode ParseVarDeclStmt(CondGuard guard, int start, bool allowTemplate)
    {
        _pos++; // consume let/var/const
        if (allowTemplate && _pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.LAngle)
            SkipAngleTemplate();
        var nameTok = ExpectIdent("variable name");
        var rawName = _tokens[nameTok].Text!;
        var declaredName = string.Equals(rawName, "_", StringComparison.Ordinal) ? null : rawName;
        var exprStart = _pos;
        ScanToSemicolon();
        var exprEnd = _pos;
        Expect(TokenKind.Semicolon, "';'");
        return new VarDeclStmtNode(guard, start, _pos, declaredName, exprStart, exprEnd);
    }

    private IfStmtNode ParseIfStmt(CondGuard guard, int start)
    {
        var branches = new List<IfBranch>();
        _pos++; // consume 'if'
        var condStart = _pos;
        ScanToOpenBrace();
        var condEnd = _pos;
        branches.Add(new IfBranch(condStart, condEnd, ParseBlock()));

        while (_pos < _tokens.Length && _tokens[_pos].IsIdent("else"))
        {
            _pos++;
            if (_pos < _tokens.Length && _tokens[_pos].IsIdent("if"))
            {
                _pos++;
                var eCondStart = _pos;
                ScanToOpenBrace();
                var eCondEnd = _pos;
                branches.Add(new IfBranch(eCondStart, eCondEnd, ParseBlock()));
            }
            else
            {
                SkipNonCondAttributes();
                branches.Add(new IfBranch(-1, -1, ParseBlock()));
                break;
            }
        }

        return new IfStmtNode(guard, start, _pos, branches);
    }

    private ForStmtNode ParseForStmt(CondGuard guard, int start)
    {
        _pos++; // consume 'for'
        Expect(TokenKind.LParen, "'('");

        var seg0Start = _pos;
        ScanForHeaderSegment();
        var seg0End = _pos;
        Expect(TokenKind.Semicolon, "';'");

        var seg1Start = _pos;
        ScanForHeaderSegment();
        var seg1End = _pos;
        Expect(TokenKind.Semicolon, "';'");

        var seg2Start = _pos;
        var paren = 0;
        var bracket = 0;
        while (_pos < _tokens.Length)
        {
            var k = _tokens[_pos].Kind;
            if (k == TokenKind.LParen) paren++;
            else if (k == TokenKind.RParen)
            {
                if (paren == 0 && bracket == 0) break;
                paren--;
            }
            else if (k == TokenKind.LBracket) bracket++;
            else if (k == TokenKind.RBracket) bracket--;
            _pos++;
        }
        var seg2End = _pos;
        Expect(TokenKind.RParen, "')'");

        string? initVarName = null;
        var initExprStart = seg0Start;
        if (seg0Start < seg0End && _tokens[seg0Start].Kind == TokenKind.Ident &&
            _tokens[seg0Start].Text is "var" or "let" or "const")
        {
            var p = seg0Start + 1;
            if (_tokens[seg0Start].Text == "var" && p < seg0End && _tokens[p].Kind == TokenKind.LAngle)
            {
                var depth = 0;
                while (p < seg0End)
                {
                    if (_tokens[p].Kind == TokenKind.LAngle) depth++;
                    else if (_tokens[p].Kind == TokenKind.RAngle && --depth == 0)
                    {
                        p++;
                        break;
                    }
                    p++;
                }
            }
            if (p < seg0End && _tokens[p].Kind == TokenKind.Ident)
            {
                var n = _tokens[p].Text!;
                initVarName = string.Equals(n, "_", StringComparison.Ordinal) ? null : n;
                initExprStart = p + 1;
            }
        }

        SkipNonCondAttributes();
        var body = ParseBlock();
        return new ForStmtNode(
            guard, start, _pos,
            initVarName, initExprStart, seg0End,
            seg1Start, seg1End,
            seg2Start, seg2End,
            body);
    }

    private WhileStmtNode ParseWhileStmt(CondGuard guard, int start)
    {
        _pos++; // consume 'while'
        var condStart = _pos;
        ScanToOpenBrace();
        var condEnd = _pos;
        var body = ParseBlock();
        return new WhileStmtNode(guard, start, _pos, condStart, condEnd, body);
    }

    private SwitchStmtNode ParseSwitchStmt(CondGuard guard, int start)
    {
        _pos++; // consume 'switch'
        var exprStart = _pos;
        ScanToOpenBrace();
        var exprEnd = _pos;
        Expect(TokenKind.LBrace, "'{'");

        var clauses = new List<SwitchClause>();
        while (_pos < _tokens.Length && _tokens[_pos].Kind != TokenKind.RBrace)
        {
            var cStart = _pos;
            ParseAttributes(allowCond: true, out var cGuard, out _, out _);
            if (_pos >= _tokens.Length || !(_tokens[_pos].IsIdent("case") || _tokens[_pos].IsIdent("default")))
                throw Error(_pos, "Expected 'case' or 'default' inside switch statement.");

            var isCase = _tokens[_pos].IsIdent("case");
            _pos++;
            var selStart = _pos;
            ScanToOpenBrace();
            var selEnd = isCase ? _pos : selStart;
            var body = ParseBlock();
            clauses.Add(new SwitchClause(cGuard, cStart, _pos, selStart, selEnd, body));
        }
        Expect(TokenKind.RBrace, "'}'");
        return new SwitchStmtNode(guard, start, _pos, exprStart, exprEnd, clauses);
    }

    private void ParseAttributes(
        bool allowCond,
        out CondGuard guard,
        out IReadOnlyList<TokenRange> attrExprRanges,
        out bool isEntryPoint)
    {
        var condKind = CondKind.None;
        BoolExpr? condExpr = null;
        var ifAttrCount = 0;
        List<TokenRange>? stripRanges = null;
        List<TokenRange>? exprRanges = null;
        isEntryPoint = false;

        while (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.At)
        {
            var attrStart = _pos++;
            var nameIdx = ExpectIdent("attribute name");
            var name = _tokens[nameIdx].Text!;

            if (name is "if" or "elif")
            {
                if (!allowCond)
                    throw Error(attrStart, $"@{name} is not allowed on this construct.");
                Expect(TokenKind.LParen, "'('");
                var expr = ParseOrExpr();
                Expect(TokenKind.RParen, "')'");
                stripRanges ??= [];
                stripRanges.Add(new TokenRange(attrStart, _pos));

                if (name == "if")
                {
                    if (condKind is CondKind.Elif or CondKind.Else)
                        throw Error(attrStart, "Cannot combine @if with @elif/@else on the same item.");
                    CheckDepth(++ifAttrCount, attrStart);
                    condKind = CondKind.If;
                    condExpr = condExpr is null ? expr : new BoolExpr.And(condExpr, expr);
                }
                else
                {
                    if (condKind != CondKind.None)
                        throw Error(attrStart, "Cannot combine multiple @elif/@if/@else on the same item.");
                    condKind = CondKind.Elif;
                    condExpr = expr;
                }
            }
            else if (name == "else")
            {
                if (!allowCond)
                    throw Error(attrStart, "@else is not allowed on this construct.");
                if (condKind != CondKind.None)
                    throw Error(attrStart, "Cannot combine @else with another conditional attribute on the same item.");
                stripRanges ??= [];
                stripRanges.Add(new TokenRange(attrStart, _pos));
                condKind = CondKind.Else;
            }
            else
            {
                if (name is "vertex" or "fragment" or "compute")
                    isEntryPoint = true;

                if (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.LParen)
                {
                    var argsStart = ++_pos;
                    var depth = 1;
                    while (_pos < _tokens.Length && depth > 0)
                    {
                        if (_tokens[_pos].Kind == TokenKind.LParen) CheckDepth(++depth, _pos);
                        else if (_tokens[_pos].Kind == TokenKind.RParen) depth--;
                        _pos++;
                    }
                    if (depth != 0)
                        throw Error(attrStart, $"Unterminated attribute '@{name}(...)'.");
                    var argsEnd = _pos - 1;
                    if (name is not ("builtin" or "interpolate" or "diagnostic"))
                    {
                        exprRanges ??= [];
                        exprRanges.Add(new TokenRange(argsStart, argsEnd));
                    }
                }
            }
        }

        guard = condKind == CondKind.None
            ? CondGuard.Empty
            : new CondGuard(condKind, condExpr, stripRanges!);
        attrExprRanges = exprRanges is null ? [] : exprRanges;
    }

    private void SkipNonCondAttributes()
    {
        while (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.At && !IsCondAttrAt(_pos))
        {
            _pos++;
            ExpectIdent("attribute name");
            if (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.LParen)
            {
                _pos++;
                var depth = 1;
                while (_pos < _tokens.Length && depth > 0)
                {
                    if (_tokens[_pos].Kind == TokenKind.LParen) depth++;
                    else if (_tokens[_pos].Kind == TokenKind.RParen) depth--;
                    _pos++;
                }
            }
        }
    }

    private bool IsCondAttrAt(int idx) =>
        idx + 1 < _tokens.Length &&
        _tokens[idx].Kind == TokenKind.At &&
        _tokens[idx + 1].Kind == TokenKind.Ident &&
        _tokens[idx + 1].Text is "if" or "elif" or "else";

    private BoolExpr ParseOrExpr()
    {
        var left = ParseAndExpr();
        var ops = 0;
        while (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.PipePipe)
        {
            CheckDepth(++ops, _pos);
            _pos++;
            left = new BoolExpr.Or(left, ParseAndExpr());
        }
        return left;
    }

    private BoolExpr ParseAndExpr()
    {
        var left = ParseUnaryExpr();
        var ops = 0;
        while (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.AmpAmp)
        {
            CheckDepth(++ops, _pos);
            _pos++;
            left = new BoolExpr.And(left, ParseUnaryExpr());
        }
        return left;
    }

    private BoolExpr ParseUnaryExpr()
    {
        if (_pos < _tokens.Length && _tokens[_pos].Kind == TokenKind.Bang)
        {
            EnterDepth(_pos);
            try
            {
                _pos++;
                return new BoolExpr.Not(ParseUnaryExpr());
            }
            finally
            {
                _depth--;
            }
        }
        return ParsePrimaryExpr();
    }

    private BoolExpr ParsePrimaryExpr()
    {
        if (_pos >= _tokens.Length)
            throw Error(_pos, "Expected boolean expression in conditional attribute.");

        if (_tokens[_pos].Kind == TokenKind.LParen)
        {
            EnterDepth(_pos);
            try
            {
                _pos++;
                var inner = ParseOrExpr();
                Expect(TokenKind.RParen, "')'");
                return inner;
            }
            finally
            {
                _depth--;
            }
        }

        if (_tokens[_pos].Kind == TokenKind.Ident)
        {
            var name = _tokens[_pos++].Text!;
            return name switch
            {
                "true" => new BoolExpr.Literal(true),
                "false" => new BoolExpr.Literal(false),
                _ => new BoolExpr.Ident(name),
            };
        }

        throw Error(_pos, $"Unexpected token '{_tokens[_pos].Slice(_source)}' in conditional expression.");
    }

    private void SkipAngleTemplate()
    {
        var start = _pos;
        Expect(TokenKind.LAngle, "'<'");
        var depth = 1;
        while (_pos < _tokens.Length && depth > 0)
        {
            if (_tokens[_pos].Kind == TokenKind.LAngle) CheckDepth(++depth, _pos);
            else if (_tokens[_pos].Kind == TokenKind.RAngle) depth--;
            _pos++;
        }
        if (depth != 0)
            throw Error(start, "Unterminated '<...>' template argument list.");
    }

    private void ScanToSemicolon()
    {
        var paren = 0;
        var bracket = 0;
        var brace = 0;
        while (_pos < _tokens.Length)
        {
            switch (_tokens[_pos].Kind)
            {
                case TokenKind.LParen: CheckDepth(++paren, _pos); break;
                case TokenKind.RParen: paren--; break;
                case TokenKind.LBracket: CheckDepth(++bracket, _pos); break;
                case TokenKind.RBracket: bracket--; break;
                case TokenKind.LBrace: CheckDepth(++brace, _pos); break;
                case TokenKind.RBrace:
                    if (paren == 0 && bracket == 0 && brace == 0) return;
                    brace--;
                    break;
                case TokenKind.Semicolon when paren == 0 && bracket == 0 && brace == 0:
                    return;
            }
            _pos++;
        }
    }

    private void ScanToOpenBrace()
    {
        var paren = 0;
        var bracket = 0;
        while (_pos < _tokens.Length)
        {
            switch (_tokens[_pos].Kind)
            {
                case TokenKind.LParen: CheckDepth(++paren, _pos); break;
                case TokenKind.RParen: paren--; break;
                case TokenKind.LBracket: CheckDepth(++bracket, _pos); break;
                case TokenKind.RBracket: bracket--; break;
                case TokenKind.LBrace when paren == 0 && bracket == 0:
                    return;
            }
            _pos++;
        }
        throw Error(_pos, "Expected '{'.");
    }

    private void ScanForHeaderSegment()
    {
        var paren = 0;
        var bracket = 0;
        while (_pos < _tokens.Length)
        {
            var k = _tokens[_pos].Kind;
            if (k == TokenKind.LParen) paren++;
            else if (k == TokenKind.RParen)
            {
                if (paren == 0 && bracket == 0) return;
                paren--;
            }
            else if (k == TokenKind.LBracket) bracket++;
            else if (k == TokenKind.RBracket) bracket--;
            else if (k == TokenKind.Semicolon && paren == 0 && bracket == 0) return;
            _pos++;
        }
    }

    private int Expect(TokenKind kind, string expected)
    {
        if (_pos >= _tokens.Length || _tokens[_pos].Kind != kind)
        {
            var found = _pos < _tokens.Length ? $"'{_tokens[_pos].Slice(_source)}'" : "end of module";
            throw Error(_pos, $"Expected {expected}, found {found}.");
        }
        return _pos++;
    }

    private int ExpectIdent(string role)
    {
        if (_pos >= _tokens.Length || _tokens[_pos].Kind != TokenKind.Ident)
        {
            var found = _pos < _tokens.Length ? $"'{_tokens[_pos].Slice(_source)}'" : "end of module";
            throw Error(_pos, $"Expected {role}, found {found}.");
        }
        return _pos++;
    }

    private InvalidOperationException Error(int tokenIndex, string message)
    {
        var offset = tokenIndex < _tokens.Length ? _tokens[tokenIndex].Start : _source.Length;
        var lineStarts = WeslLexer.ComputeLineStarts(_source);
        var (line, col) = WeslLexer.LocateOffset(lineStarts, offset);
        return new InvalidOperationException($"WESL parse error in '{_modulePath}' ({line}:{col}): {message}");
    }
}

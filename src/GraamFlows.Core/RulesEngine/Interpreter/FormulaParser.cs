namespace GraamFlows.RulesEngine.Interpreter;

/// <summary>
///     A recursive-descent parser for the waterfall formula DSL. It recognises only the grammar
///     the corpus uses — arithmetic, comparison, short-circuiting logical, ternary, unary, calls,
///     member access, parenthesised grouping, and the <c>if (expr) stmt [else stmt]</c> statement
///     form — and throws <see cref="FormulaParseException" /> on anything outside it. It emits an
///     AST; it never produces code.
///
///     Operator precedence mirrors C# (low to high): ternary, ||, &amp;&amp;, equality,
///     relational, additive, multiplicative, unary, postfix (call / member), primary.
/// </summary>
public sealed class FormulaParser
{
    private readonly List<Token> _tokens;
    private int _i;

    private FormulaParser(List<Token> tokens) => _tokens = tokens;

    public static IReadOnlyList<FormulaStmt> ParseStatements(string formula)
    {
        var parser = new FormulaParser(new FormulaLexer(formula).Tokenize());
        var statements = new List<FormulaStmt>();
        while (!parser.AtEnd)
        {
            statements.Add(parser.ParseStatement());
            parser.ConsumeOptionalSemicolons();
        }

        return statements;
    }

    public static FormulaExpr ParseExpression(string formula)
    {
        var parser = new FormulaParser(new FormulaLexer(formula).Tokenize());
        var expr = parser.Expression();
        parser.ConsumeOptionalSemicolons();
        if (!parser.AtEnd)
            throw new FormulaParseException(
                $"Unexpected trailing tokens after expression (at '{parser.Current.Text}') in formula.");
        return expr;
    }

    private bool AtEnd => Current.Type == TokenType.End;
    private Token Current => _tokens[_i];

    private Token Advance() => _tokens[_i++];

    private bool IsOp(string op) => Current.Type == TokenType.Operator && Current.Text == op;
    private bool IsPunct(string p) => Current.Type == TokenType.Punct && Current.Text == p;

    private bool IsKeyword(string kw) =>
        Current.Type == TokenType.Identifier && Current.Text == kw;

    private void Expect(string punct)
    {
        if (!IsPunct(punct))
            throw new FormulaParseException(
                $"Expected '{punct}' but found '{Current.Text}' at position {Current.Position} in formula.");
        Advance();
    }

    private void ConsumeOptionalSemicolons()
    {
        while (IsPunct(";"))
            Advance();
    }

    // ---- statements --------------------------------------------------------------------------

    private FormulaStmt ParseStatement()
    {
        if (IsKeyword("if"))
            return ParseIf();
        if (IsPunct("{"))
            return ParseBlock();
        return new ExprStmt(Expression());
    }

    private FormulaStmt ParseIf()
    {
        Advance(); // 'if'
        Expect("(");
        var cond = Expression();
        Expect(")");
        var then = ParseStatement();
        FormulaStmt? @else = null;
        // Allow an optional ';' between the then-statement and 'else'.
        var save = _i;
        ConsumeOptionalSemicolons();
        if (IsKeyword("else"))
        {
            Advance();
            @else = ParseStatement();
        }
        else
        {
            _i = save;
        }

        return new IfStmt(cond, then, @else);
    }

    private FormulaStmt ParseBlock()
    {
        Expect("{");
        var statements = new List<FormulaStmt>();
        while (!IsPunct("}"))
        {
            if (AtEnd)
                throw new FormulaParseException("Unterminated '{' block in formula.");
            statements.Add(ParseStatement());
            ConsumeOptionalSemicolons();
        }

        Expect("}");
        return new BlockStmt(statements);
    }

    // ---- expressions -------------------------------------------------------------------------

    private FormulaExpr Expression() => Ternary();

    private FormulaExpr Ternary()
    {
        var cond = LogicalOr();
        if (IsOp("?"))
        {
            Advance();
            var whenTrue = Expression();
            if (!IsOp(":"))
                throw new FormulaParseException(
                    $"Expected ':' in ternary but found '{Current.Text}' at position {Current.Position}.");
            Advance();
            var whenFalse = Expression(); // right-associative
            return new TernaryExpr(cond, whenTrue, whenFalse);
        }

        return cond;
    }

    private FormulaExpr LogicalOr()
    {
        var left = LogicalAnd();
        while (IsOp("||"))
        {
            Advance();
            left = new LogicalExpr("||", left, LogicalAnd());
        }

        return left;
    }

    private FormulaExpr LogicalAnd()
    {
        var left = Equality();
        while (IsOp("&&"))
        {
            Advance();
            left = new LogicalExpr("&&", left, Equality());
        }

        return left;
    }

    private FormulaExpr Equality()
    {
        var left = Relational();
        while (IsOp("==") || IsOp("!="))
        {
            var op = Advance().Text;
            left = new BinaryExpr(op, left, Relational());
        }

        return left;
    }

    private FormulaExpr Relational()
    {
        var left = Additive();
        while (IsOp("<") || IsOp("<=") || IsOp(">") || IsOp(">="))
        {
            var op = Advance().Text;
            left = new BinaryExpr(op, left, Additive());
        }

        return left;
    }

    private FormulaExpr Additive()
    {
        var left = Multiplicative();
        while (IsOp("+") || IsOp("-"))
        {
            var op = Advance().Text;
            left = new BinaryExpr(op, left, Multiplicative());
        }

        return left;
    }

    private FormulaExpr Multiplicative()
    {
        var left = Unary();
        while (IsOp("*") || IsOp("/") || IsOp("%"))
        {
            var op = Advance().Text;
            left = new BinaryExpr(op, left, Unary());
        }

        return left;
    }

    private FormulaExpr Unary()
    {
        if (IsOp("-") || IsOp("!"))
        {
            var op = Advance().Text;
            return new UnaryExpr(op, Unary());
        }

        return Postfix();
    }

    private FormulaExpr Postfix()
    {
        var expr = Primary();
        while (true)
        {
            if (IsPunct("."))
            {
                Advance();
                if (Current.Type != TokenType.Identifier)
                    throw new FormulaParseException(
                        $"Expected a member name after '.' but found '{Current.Text}' at position {Current.Position}.");
                expr = new MemberExpr(expr, Advance().Text);
            }
            else
            {
                break;
            }
        }

        return expr;
    }

    private FormulaExpr Primary()
    {
        var tok = Current;
        switch (tok.Type)
        {
            case TokenType.Number:
                Advance();
                return new NumberLiteral(tok.Number, tok.IsIntegral, tok.Integral);
            case TokenType.String:
                Advance();
                return new StringLiteral(tok.Text);
            case TokenType.Identifier:
                if (tok.Text == "true")
                {
                    Advance();
                    return new BoolLiteral(true);
                }

                if (tok.Text == "false")
                {
                    Advance();
                    return new BoolLiteral(false);
                }

                if (tok.Text == "null")
                {
                    Advance();
                    return NullLiteral.Instance;
                }

                if (tok.Text is "if" or "else")
                    throw new FormulaParseException(
                        $"'{tok.Text}' is a statement keyword and cannot appear in an expression (position {tok.Position}).");

                Advance();
                if (IsPunct("("))
                    return ParseCall(tok.Text);
                return new Identifier(tok.Text);
            case TokenType.Punct when tok.Text == "(":
                Advance();
                var inner = Expression();
                Expect(")");
                return inner;
            default:
                throw new FormulaParseException(
                    $"Unexpected token '{tok.Text}' at position {tok.Position} in formula.");
        }
    }

    private FormulaExpr ParseCall(string name)
    {
        Expect("(");
        var args = new List<FormulaExpr>();
        if (!IsPunct(")"))
        {
            args.Add(Expression());
            while (IsPunct(","))
            {
                Advance();
                args.Add(Expression());
            }
        }

        Expect(")");
        return new CallExpr(name, args);
    }
}

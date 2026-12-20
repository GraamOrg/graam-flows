using System.Globalization;
using System.Text;

namespace GraamFlows.RulesEngine.Interpreter;

public enum TokenType
{
    Number,
    String,
    Identifier,
    Operator,   // + - * / % ! < <= > >= == != && || ? :
    Punct,      // ( ) , . ; { }
    End
}

public readonly struct Token
{
    public Token(TokenType type, string text, int position, double number = 0, bool isIntegral = false,
        long integral = 0)
    {
        Type = type;
        Text = text;
        Position = position;
        Number = number;
        IsIntegral = isIntegral;
        Integral = integral;
    }

    public TokenType Type { get; }
    public string Text { get; }
    public int Position { get; }
    public double Number { get; }
    public bool IsIntegral { get; }
    public long Integral { get; }
}

/// <summary>
///     Turns a formula string into tokens. It accepts exactly the lexical grammar the waterfall
///     corpus uses — numbers (integer, decimal, leading-dot, scientific), single-quoted string
///     literals, identifiers, and the operator/punctuation set — and throws
///     <see cref="FormulaParseException" /> on anything else, so no character sequence can mean
///     more than a token. It never interprets a string literal as code.
/// </summary>
public sealed class FormulaLexer
{
    private readonly string _src;
    private int _pos;

    public FormulaLexer(string src) => _src = src ?? string.Empty;

    public List<Token> Tokenize()
    {
        var tokens = new List<Token>();
        Token t;
        do
        {
            t = Next();
            tokens.Add(t);
        } while (t.Type != TokenType.End);

        return tokens;
    }

    private Token Next()
    {
        SkipWhitespace();
        if (_pos >= _src.Length)
            return new Token(TokenType.End, string.Empty, _pos);

        var c = _src[_pos];
        var start = _pos;

        // String literal: '...'. A doubled '' inside is a literal single quote.
        if (c == '\'')
            return ReadString();

        // Number: digit, or leading '.' followed by a digit.
        if (char.IsDigit(c) || (c == '.' && _pos + 1 < _src.Length && char.IsDigit(_src[_pos + 1])))
            return ReadNumber();

        // Identifier / keyword.
        if (char.IsLetter(c) || c == '_')
        {
            while (_pos < _src.Length && (char.IsLetterOrDigit(_src[_pos]) || _src[_pos] == '_'))
                _pos++;
            return new Token(TokenType.Identifier, _src.Substring(start, _pos - start), start);
        }

        // Two-character operators.
        if (_pos + 1 < _src.Length)
        {
            var two = _src.Substring(_pos, 2);
            switch (two)
            {
                case "<=":
                case ">=":
                case "==":
                case "!=":
                case "&&":
                case "||":
                    _pos += 2;
                    return new Token(TokenType.Operator, two, start);
            }
        }

        switch (c)
        {
            case '+':
            case '-':
            case '*':
            case '/':
            case '%':
            case '!':
            case '<':
            case '>':
            case '?':
            case ':':
                _pos++;
                return new Token(TokenType.Operator, c.ToString(), start);
            case '(':
            case ')':
            case ',':
            case '.':
            case ';':
            case '{':
            case '}':
                _pos++;
                return new Token(TokenType.Punct, c.ToString(), start);
        }

        throw new FormulaParseException($"Unexpected character '{c}' at position {_pos} in formula.");
    }

    private Token ReadString()
    {
        var start = _pos;
        _pos++; // opening quote
        var sb = new StringBuilder();
        while (_pos < _src.Length)
        {
            var c = _src[_pos];
            if (c == '\'')
            {
                // Doubled '' is an escaped single quote; a lone ' closes the literal.
                if (_pos + 1 < _src.Length && _src[_pos + 1] == '\'')
                {
                    sb.Append('\'');
                    _pos += 2;
                    continue;
                }

                _pos++; // closing quote
                return new Token(TokenType.String, sb.ToString(), start);
            }

            sb.Append(c);
            _pos++;
        }

        throw new FormulaParseException($"Unterminated string literal starting at position {start} in formula.");
    }

    private Token ReadNumber()
    {
        var start = _pos;
        var isReal = false;

        while (_pos < _src.Length && char.IsDigit(_src[_pos]))
            _pos++;

        if (_pos < _src.Length && _src[_pos] == '.')
        {
            isReal = true;
            _pos++;
            while (_pos < _src.Length && char.IsDigit(_src[_pos]))
                _pos++;
        }

        if (_pos < _src.Length && (_src[_pos] == 'e' || _src[_pos] == 'E'))
        {
            isReal = true;
            _pos++;
            if (_pos < _src.Length && (_src[_pos] == '+' || _src[_pos] == '-'))
                _pos++;
            if (_pos >= _src.Length || !char.IsDigit(_src[_pos]))
                throw new FormulaParseException($"Malformed exponent in number at position {start} in formula.");
            while (_pos < _src.Length && char.IsDigit(_src[_pos]))
                _pos++;
        }

        var text = _src.Substring(start, _pos - start);
        var value = double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture);
        if (!isReal && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var integral))
            return new Token(TokenType.Number, text, start, value, true, integral);
        return new Token(TokenType.Number, text, start, value);
    }

    private void SkipWhitespace()
    {
        while (_pos < _src.Length && char.IsWhiteSpace(_src[_pos]))
            _pos++;
    }
}

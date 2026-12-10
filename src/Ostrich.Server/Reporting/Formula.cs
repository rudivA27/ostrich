using System.Globalization;
using System.Text;

namespace Ostrich.Server.Reporting;

/// <summary>
/// Formulas for calculated tags, evaluated per hourly or daily bucket over the reported rollups
/// of other tags. Syntax:
/// <list type="bullet">
/// <item>Tags in square brackets: <c>[Line1.Tonnes]</c> (its total if it has one, else its average),
/// or a field: <c>[Kiln.Temp].max</c> (<c>total avg min max first last</c>).</item>
/// <item>Numbers, <c>+ - * / ^</c>, brackets, comparisons <c>&lt; &lt;= &gt; &gt;= = &lt;&gt;</c>, <c>and</c>, <c>or</c>, <c>not</c>.</item>
/// <item><c>hours</c>: length of the bucket in hours (for example a total divided by hours = an hourly rate).</item>
/// <item>Functions: <c>abs</c>, <c>sqrt</c>, <c>round(x[, digits])</c>, <c>min(a, b, ...)</c>, <c>max(a, b, ...)</c>,
/// <c>if(condition, then, else)</c>, <c>nz(x[, default])</c> (a missing value counts as 0 or the default).</item>
/// </list>
/// A missing input gives no result (unless wrapped in <c>nz</c>); dividing by zero gives no result.
/// The text is only ever parsed into this tree: it never reaches SQL.
/// </summary>
public sealed class Formula
{
    public static readonly string[] TagFields = ["total", "avg", "min", "max", "first", "last"];
    private static readonly string[] Functions = ["abs", "sqrt", "round", "min", "max", "if", "nz"];

    public string Text { get; }
    public Node Root { get; }
    /// <summary>Tag names used, in order of first use (case kept as written).</summary>
    public IReadOnlyList<string> TagNames { get; }

    private Formula(string text, Node root, IReadOnlyList<string> names)
    {
        Text = text;
        Root = root;
        TagNames = names;
    }

    /// <summary>Parses a formula; throws <see cref="FormatException"/> with a readable message.</summary>
    public static Formula Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new FormatException("Enter a formula.");
        if (text.Length > 4000) throw new FormatException("The formula is too long (4000 characters at most).");
        var p = new Parser(text);
        var root = p.ParseExpression();
        p.ExpectEnd();
        return new Formula(text.Trim(), root, p.Names);
    }

    /// <summary>Gets an input value: (tag name, field or null for the default) → value or null when missing.</summary>
    public delegate double? Lookup(string tag, string? field);

    public double? Evaluate(Lookup lookup, double hours)
    {
        var v = Root.Eval(new Context(lookup, hours));
        return v is { } d && (double.IsNaN(d) || double.IsInfinity(d)) ? null : v;
    }

    public sealed record Context(Lookup Lookup, double Hours);

    public abstract record Node
    {
        public abstract double? Eval(Context c);
    }

    public sealed record Number(double Value) : Node
    {
        public override double? Eval(Context c) => Value;
    }

    public sealed record Hours : Node
    {
        public override double? Eval(Context c) => c.Hours;
    }

    public sealed record TagValue(string Tag, string? Field) : Node
    {
        public override double? Eval(Context c) => c.Lookup(Tag, Field);
    }

    public sealed record Unary(char Op, Node Operand) : Node
    {
        public override double? Eval(Context c)
        {
            var v = Operand.Eval(c);
            if (v is null) return null;
            return Op == '-' ? -v : v == 0 ? 1 : 0; // '!' = not
        }
    }

    public sealed record Binary(string Op, Node Left, Node Right) : Node
    {
        public override double? Eval(Context c)
        {
            var a = Left.Eval(c);
            if (Op == "and" && a == 0) return 0;
            if (Op == "or" && a is { } t && t != 0) return 1;
            var b = Right.Eval(c);
            if (a is not { } x || b is not { } y) return null;
            return Op switch
            {
                "+" => x + y,
                "-" => x - y,
                "*" => x * y,
                "/" => y == 0 ? null : x / y,
                "^" => Math.Pow(x, y),
                "<" => x < y ? 1 : 0,
                "<=" => x <= y ? 1 : 0,
                ">" => x > y ? 1 : 0,
                ">=" => x >= y ? 1 : 0,
                "=" => x == y ? 1 : 0,
                "<>" => x != y ? 1 : 0,
                "and" => x != 0 && y != 0 ? 1 : 0,
                "or" => x != 0 || y != 0 ? 1 : 0,
                _ => null,
            };
        }
    }

    public sealed record Call(string Name, IReadOnlyList<Node> Args) : Node
    {
        public override double? Eval(Context c)
        {
            switch (Name)
            {
                case "if":
                {
                    var cond = Args[0].Eval(c);
                    if (cond is null) return null;
                    return cond != 0 ? Args[1].Eval(c) : Args[2].Eval(c);
                }
                case "nz":
                    return Args[0].Eval(c) ?? (Args.Count > 1 ? Args[1].Eval(c) : 0);
            }
            var values = new double[Args.Count];
            for (var i = 0; i < Args.Count; i++)
            {
                if (Args[i].Eval(c) is not { } v) return null;
                values[i] = v;
            }
            return Name switch
            {
                "abs" => Math.Abs(values[0]),
                "sqrt" => values[0] < 0 ? null : Math.Sqrt(values[0]),
                "round" => Math.Round(values[0], values.Length > 1 ? (int)Math.Clamp(values[1], 0, 15) : 0, MidpointRounding.AwayFromZero),
                "min" => values.Min(),
                "max" => values.Max(),
                _ => null,
            };
        }
    }

    private sealed class Parser(string s)
    {
        private int _pos;
        private readonly List<string> _names = [];
        public IReadOnlyList<string> Names => _names;

        private FormatException Error(string message) => new($"{message} (at character {Math.Min(_pos, s.Length) + 1}).");

        private void SkipSpace()
        {
            while (_pos < s.Length && char.IsWhiteSpace(s[_pos])) _pos++;
        }

        private bool Accept(string token)
        {
            SkipSpace();
            if (string.Compare(s, _pos, token, 0, token.Length, StringComparison.OrdinalIgnoreCase) != 0) return false;
            // Words must not run on into a longer word (and / android).
            if (char.IsLetter(token[0]) && _pos + token.Length < s.Length && (char.IsLetterOrDigit(s[_pos + token.Length]) || s[_pos + token.Length] == '_'))
                return false;
            _pos += token.Length;
            return true;
        }

        private void Expect(string token)
        {
            if (!Accept(token)) throw Error($"Expected '{token}'");
        }

        public void ExpectEnd()
        {
            SkipSpace();
            if (_pos < s.Length) throw Error($"Unexpected '{s[_pos]}'");
        }

        public Node ParseExpression() => ParseOr();

        private Node ParseOr()
        {
            var left = ParseAnd();
            while (Accept("or")) left = new Binary("or", left, ParseAnd());
            return left;
        }

        private Node ParseAnd()
        {
            var left = ParseNot();
            while (Accept("and")) left = new Binary("and", left, ParseNot());
            return left;
        }

        private Node ParseNot() => Accept("not") ? new Unary('!', ParseNot()) : ParseComparison();

        private Node ParseComparison()
        {
            var left = ParseAdditive();
            foreach (var op in new[] { "<=", ">=", "<>", "!=", "==", "<", ">", "=" })
            {
                if (Accept(op))
                {
                    var norm = op switch { "!=" => "<>", "==" => "=", _ => op };
                    return new Binary(norm, left, ParseAdditive());
                }
            }
            return left;
        }

        private Node ParseAdditive()
        {
            var left = ParseMultiplicative();
            while (true)
            {
                if (Accept("+")) left = new Binary("+", left, ParseMultiplicative());
                else if (Accept("-")) left = new Binary("-", left, ParseMultiplicative());
                else return left;
            }
        }

        private Node ParseMultiplicative()
        {
            var left = ParseUnary();
            while (true)
            {
                if (Accept("*")) left = new Binary("*", left, ParseUnary());
                else if (Accept("/")) left = new Binary("/", left, ParseUnary());
                else return left;
            }
        }

        private Node ParseUnary()
        {
            if (Accept("-")) return new Unary('-', ParseUnary());
            if (Accept("+")) return ParseUnary();
            return ParsePower();
        }

        private Node ParsePower()
        {
            var b = ParsePrimary();
            return Accept("^") ? new Binary("^", b, ParseUnary()) : b;
        }

        private Node ParsePrimary()
        {
            SkipSpace();
            if (_pos >= s.Length) throw Error("The formula ends too early");
            var ch = s[_pos];
            if (ch == '(')
            {
                _pos++;
                var e = ParseExpression();
                Expect(")");
                return e;
            }
            if (ch == '[')
            {
                var end = s.IndexOf(']', _pos + 1);
                if (end < 0) throw Error("Missing ']' after the tag name");
                var name = s[(_pos + 1)..end].Trim();
                if (name.Length == 0) throw Error("Empty tag name");
                _pos = end + 1;
                string? field = null;
                if (_pos < s.Length && s[_pos] == '.')
                {
                    _pos++;
                    var f = Word();
                    field = TagFields.FirstOrDefault(x => x.Equals(f, StringComparison.OrdinalIgnoreCase))
                            ?? (f.Equals("average", StringComparison.OrdinalIgnoreCase) ? "avg" : null)
                            ?? throw Error($"Unknown field '.{f}': use .{string.Join(", .", TagFields)}");
                }
                if (!_names.Contains(name, StringComparer.OrdinalIgnoreCase)) _names.Add(name);
                return new TagValue(name, field);
            }
            if (char.IsDigit(ch) || ch == '.')
            {
                var start = _pos;
                while (_pos < s.Length && (char.IsDigit(s[_pos]) || s[_pos] == '.')) _pos++;
                if (_pos < s.Length && (s[_pos] == 'e' || s[_pos] == 'E'))
                {
                    var save = _pos;
                    _pos++;
                    if (_pos < s.Length && (s[_pos] == '+' || s[_pos] == '-')) _pos++;
                    if (_pos < s.Length && char.IsDigit(s[_pos])) { while (_pos < s.Length && char.IsDigit(s[_pos])) _pos++; }
                    else _pos = save;
                }
                if (!double.TryParse(s.AsSpan(start, _pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                    throw Error($"'{s[start.._pos]}' is not a number (use a dot for decimals)");
                return new Number(v);
            }
            if (char.IsLetter(ch))
            {
                var start = _pos;
                var w = Word().ToLowerInvariant();
                if (w == "hours") return new Hours();
                if (!Functions.Contains(w))
                {
                    _pos = start;
                    throw Error($"Unknown name '{w}'. Put tag names in square brackets, e.g. [{w}]");
                }
                Expect("(");
                var args = new List<Node> { ParseExpression() };
                while (Accept(",")) args.Add(ParseExpression());
                Expect(")");
                var (minArgs, maxArgs) = w switch
                {
                    "abs" or "sqrt" => (1, 1),
                    "round" or "nz" => (1, 2),
                    "if" => (3, 3),
                    _ => (1, 50),
                };
                if (args.Count < minArgs || args.Count > maxArgs)
                    throw Error(minArgs == maxArgs ? $"{w}() takes {minArgs} argument(s)" : $"{w}() takes {minArgs} to {maxArgs} arguments");
                return new Call(w, args);
            }
            throw Error($"Unexpected '{ch}'");
        }

        private string Word()
        {
            var start = _pos;
            while (_pos < s.Length && (char.IsLetterOrDigit(s[_pos]) || s[_pos] == '_')) _pos++;
            if (_pos == start) throw Error("Expected a name");
            return s[start.._pos];
        }
    }

    /// <summary>Formats a value for messages and previews.</summary>
    public static string Show(double? v) =>
        v is { } d ? d.ToString(Math.Abs(d) >= 1000 ? "N0" : "0.###", CultureInfo.InvariantCulture) : "—";
}

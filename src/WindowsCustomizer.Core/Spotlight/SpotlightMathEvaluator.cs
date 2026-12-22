using System.Globalization;
using System.Text.RegularExpressions;

namespace WindowsCustomizer.Core.Spotlight;

/// <summary>
/// Safe, zero-dependency inline math &amp; unit conversion evaluator for Spotlight.
/// Supports + - * / % ^ ( ), sqrt/abs/round/sin/cos/tan, pi/e, and common unit conversions.
/// </summary>
public static partial class SpotlightMathEvaluator
{
    public static bool TryEvaluate(string input, out string displayResult, out string rawValue, out string detail)
    {
        displayResult = string.Empty;
        rawValue = string.Empty;
        detail = string.Empty;

        if (string.IsNullOrWhiteSpace(input)) return false;
        string trimmed = input.Trim();

        // 1. Check unit conversions first (e.g. "100 cm to in", "25 c to f", "5 km in mi")
        if (TryConvertUnit(trimmed, out displayResult, out rawValue, out detail))
            return true;

        // 2. Quick guard: must contain at least one digit and one operator/function
        if (!trimmed.Any(char.IsDigit)) return false;
        if (!trimmed.Any(c => c is '+' or '-' or '*' or '/' or '^' or '%' or '(' or '×' or '÷'))
            return false;

        string normalized = trimmed
            .Replace("×", "*")
            .Replace("÷", "/")
            .Replace("−", "-")
            .Replace(",", ".");

        try
        {
            var parser = new Parser(normalized);
            double value = parser.ParseExpression();
            if (!parser.IsAtEnd || double.IsNaN(value) || double.IsInfinity(value))
                return false;

            rawValue = value.ToString("G12", CultureInfo.InvariantCulture);
            displayResult = Math.Abs(value - Math.Round(value)) < 1e-10
                ? ((long)Math.Round(value)).ToString("N0", CultureInfo.CurrentCulture)
                : value.ToString("0.######", CultureInfo.CurrentCulture);
            detail = $"{trimmed} = {displayResult}";
            return true;
        }
        catch
        {
            return false;
        }
    }

    [GeneratedRegex(@"^\s*(-?\d+(?:[.,]\d+)?)\s*([a-zA-Z°]+)\s+(?:to|in|в|у)\s+([a-zA-Z°]+)\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex UnitRegex();

    private static bool TryConvertUnit(string input, out string display, out string raw, out string detail)
    {
        display = raw = detail = string.Empty;
        var m = UnitRegex().Match(input);
        if (!m.Success) return false;

        if (!double.TryParse(m.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            return false;

        string from = m.Groups[2].Value.ToLowerInvariant().TrimStart('°');
        string to = m.Groups[3].Value.ToLowerInvariant().TrimStart('°');

        double? result = (from, to) switch
        {
            ("cm", "in") => v / 2.54,
            ("in", "cm") => v * 2.54,
            ("m", "ft") => v * 3.2808399,
            ("ft", "m") => v / 3.2808399,
            ("km", "mi") => v * 0.62137119,
            ("mi", "km") => v / 0.62137119,
            ("m", "cm") => v * 100.0,
            ("cm", "m") => v / 100.0,
            ("km", "m") => v * 1000.0,
            ("m", "km") => v / 1000.0,
            ("kg", "lb") or ("kg", "lbs") => v * 2.20462262,
            ("lb", "kg") or ("lbs", "kg") => v / 2.20462262,
            ("g", "oz") => v / 28.3495231,
            ("oz", "g") => v * 28.3495231,
            ("kg", "g") => v * 1000.0,
            ("g", "kg") => v / 1000.0,
            ("c", "f") => v * 9.0 / 5.0 + 32.0,
            ("f", "c") => (v - 32.0) * 5.0 / 9.0,
            ("c", "k") => v + 273.15,
            ("k", "c") => v - 273.15,
            ("gb", "mb") => v * 1024.0,
            ("mb", "gb") => v / 1024.0,
            ("tb", "gb") => v * 1024.0,
            ("gb", "tb") => v / 1024.0,
            _ => null
        };

        if (result is null) return false;
        double r = result.Value;
        raw = r.ToString("0.####", CultureInfo.InvariantCulture);
        display = $"{r:0.####} {to}";
        detail = $"{v:0.####} {from} = {display}";
        return true;
    }

    private sealed class Parser(string s)
    {
        private int _pos;
        public bool IsAtEnd { get { SkipWs(); return _pos >= s.Length; } }

        private void SkipWs() { while (_pos < s.Length && char.IsWhiteSpace(s[_pos])) _pos++; }
        private char Peek() { SkipWs(); return _pos < s.Length ? s[_pos] : '\0'; }

        public double ParseExpression()
        {
            double left = ParseTerm();
            while (true)
            {
                char c = Peek();
                if (c == '+') { _pos++; left += ParseTerm(); }
                else if (c == '-') { _pos++; left -= ParseTerm(); }
                else break;
            }
            return left;
        }

        private double ParseTerm()
        {
            double left = ParsePower();
            while (true)
            {
                char c = Peek();
                if (c == '*') { _pos++; left *= ParsePower(); }
                else if (c == '/') { _pos++; double d = ParsePower(); if (Math.Abs(d) < 1e-15) throw new DivideByZeroException(); left /= d; }
                else if (c == '%') { _pos++; left %= ParsePower(); }
                else break;
            }
            return left;
        }

        private double ParsePower()
        {
            double baseVal = ParseUnary();
            if (Peek() == '^')
            {
                _pos++;
                return Math.Pow(baseVal, ParsePower());
            }
            return baseVal;
        }

        private double ParseUnary()
        {
            char c = Peek();
            if (c == '+') { _pos++; return ParseUnary(); }
            if (c == '-') { _pos++; return -ParseUnary(); }
            return ParsePrimary();
        }

        private double ParsePrimary()
        {
            SkipWs();
            if (_pos >= s.Length) throw new FormatException();

            if (s[_pos] == '(')
            {
                _pos++;
                double val = ParseExpression();
                if (Peek() != ')') throw new FormatException();
                _pos++;
                return val;
            }

            if (char.IsLetter(s[_pos]))
            {
                int start = _pos;
                while (_pos < s.Length && char.IsLetter(s[_pos])) _pos++;
                string ident = s[start.._pos].ToLowerInvariant();
                if (ident == "pi") return Math.PI;
                if (ident == "e") return Math.E;

                if (Peek() != '(') throw new FormatException();
                _pos++;
                double arg = ParseExpression();
                if (Peek() != ')') throw new FormatException();
                _pos++;

                return ident switch
                {
                    "sqrt" => Math.Sqrt(arg),
                    "abs" => Math.Abs(arg),
                    "round" => Math.Round(arg),
                    "floor" => Math.Floor(arg),
                    "ceil" => Math.Ceiling(arg),
                    "sin" => Math.Sin(arg),
                    "cos" => Math.Cos(arg),
                    "tan" => Math.Tan(arg),
                    "log" => Math.Log10(arg),
                    "ln" => Math.Log(arg),
                    _ => throw new FormatException()
                };
            }

            int numStart = _pos;
            bool hasDot = false;
            while (_pos < s.Length && (char.IsDigit(s[_pos]) || (!hasDot && s[_pos] == '.')))
            {
                if (s[_pos] == '.') hasDot = true;
                _pos++;
            }
            if (numStart == _pos) throw new FormatException();
            return double.Parse(s[numStart.._pos], CultureInfo.InvariantCulture);
        }
    }
}

using System.Globalization;
using System.Text.RegularExpressions;

namespace InputGuard.Core.Productivity;

public sealed record QuickEvalResult(
    bool IsValid,
    double NumericValue,
    string FormattedDecimal,
    string? FormattedHex,
    string? SubtitleHint = null,
    string? RawCopyText = null)
{
    public static readonly QuickEvalResult Invalid = new(false, 0, string.Empty, null);
}

/// <summary>
/// Safe, deterministic recursive-descent math, percentage, money-shorthand, unit &amp; color evaluator
/// for the Command Palette:
/// - Standard &amp; scientific math: +, -, *, /, %, ^, (), 0xHEX, pi, e, sqrt, abs, round, floor, ceil, sin, cos, tan, ln, log
/// - Everyday money/magnitude suffixes: k / ng (×1,000), tr (×1,000,000), ty / b (×1,000,000,000) -> e.g. "350k * 4", "1.5tr - 280k"
/// - Natural percentages: "15% of 2.4tr", "500k + 8%", "1.2tr - 15%" (while preserving "17 % 5 = 2" binary modulo)
/// - Offline unit &amp; color conversions: "2048 mb to gb", "24px to rem", "100c to f", "#38BDF8", "rgb(56, 189, 248)"
/// </summary>
public static partial class QuickExpressionEvaluator
{
    private const int MaxRecursionDepth = 48;

    [GeneratedRegex(@"^#(?<r>[0-9A-Fa-f]{2})(?<g>[0-9A-Fa-f]{2})(?<b>[0-9A-Fa-f]{2})$", RegexOptions.CultureInvariant)]
    private static partial Regex HexColorRegex();

    [GeneratedRegex(@"^rgb\s*\(\s*(?<r>\d{1,3})\s*,\s*(?<g>\d{1,3})\s*,\s*(?<b>\d{1,3})\s*\)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RgbColorRegex();

    [GeneratedRegex(@"^(?<val>[+-]?\d+(?:\.\d+)?)\s*(?<src>[A-Za-z°]+)\s*(?:to|in|sang|->)\s*(?<dst>[A-Za-z°]+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex UnitConversionRegex();

    public static QuickEvalResult TryEvaluate(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput) || rawInput.Length > 256)
        {
            return QuickEvalResult.Invalid;
        }

        string trimmed = rawInput.Trim();
        if (trimmed.StartsWith('='))
        {
            trimmed = trimmed[1..].Trim();
        }

        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return QuickEvalResult.Invalid;
        }

        // 1. Color conversions (#RRGGBB <-> rgb(R, G, B))
        if (TryEvaluateColorConversion(trimmed, out QuickEvalResult colorRes))
        {
            return colorRes;
        }

        // 2. Offline unit conversions ("2048 mb to gb", "24px to rem", "37c to f", etc.)
        if (TryEvaluateUnitConversion(trimmed, out QuickEvalResult unitRes))
        {
            return unitRes;
        }

        // 3. Normalize natural percentage "of" / "cua" / "của" phrases (e.g. "15% of 2.4tr" -> "(15 / 100) * (2.4tr)")
        string normalized = NormalizePercentageOfSyntax(trimmed);

        if (!LooksLikeMathIntent(normalized))
        {
            return QuickEvalResult.Invalid;
        }

        var parser = new Parser(normalized);
        if (!parser.TryParseFullExpression(out double result)
            || double.IsNaN(result)
            || double.IsInfinity(result))
        {
            return QuickEvalResult.Invalid;
        }

        if (Math.Abs(result) < 1e-15)
        {
            result = 0.0;
        }

        string formatted = FormatNumberClean(result);
        string? hex = null;
        if (Math.Abs(result - Math.Truncate(result)) < 1e-9
            && result is >= 0 and <= long.MaxValue)
        {
            long intVal = (long)Math.Round(result);
            hex = $"0x{intVal:X}";
        }

        return new QuickEvalResult(
            IsValid: true,
            NumericValue: result,
            FormattedDecimal: formatted,
            FormattedHex: hex,
            SubtitleHint: null,
            RawCopyText: formatted.Replace(",", string.Empty));
    }

    private static bool TryEvaluateColorConversion(string input, out QuickEvalResult result)
    {
        Match hexMatch = HexColorRegex().Match(input);
        if (hexMatch.Success)
        {
            byte r = Convert.ToByte(hexMatch.Groups["r"].Value, 16);
            byte g = Convert.ToByte(hexMatch.Groups["g"].Value, 16);
            byte b = Convert.ToByte(hexMatch.Groups["b"].Value, 16);
            string rgb = $"rgb({r}, {g}, {b})";
            string upperHex = $"#{r:X2}{g:X2}{b:X2}";
            int packed = (r << 16) | (g << 8) | b;
            result = new QuickEvalResult(true, packed, rgb, upperHex, $"Mã màu {upperHex} ↔ {rgb} (Enter để chép)", rgb);
            return true;
        }

        Match rgbMatch = RgbColorRegex().Match(input);
        if (rgbMatch.Success
            && int.TryParse(rgbMatch.Groups["r"].Value, out int rr) && rr is >= 0 and <= 255
            && int.TryParse(rgbMatch.Groups["g"].Value, out int gg) && gg is >= 0 and <= 255
            && int.TryParse(rgbMatch.Groups["b"].Value, out int bb) && bb is >= 0 and <= 255)
        {
            string hex = $"#{rr:X2}{gg:X2}{bb:X2}";
            int packed = (rr << 16) | (gg << 8) | bb;
            result = new QuickEvalResult(true, packed, hex, $"0x{rr:X2}{gg:X2}{bb:X2}", $"rgb({rr}, {gg}, {bb}) → {hex} (Enter để chép)", hex);
            return true;
        }

        result = QuickEvalResult.Invalid;
        return false;
    }

    private static bool TryEvaluateUnitConversion(string input, out QuickEvalResult result)
    {
        result = QuickEvalResult.Invalid;
        Match m = UnitConversionRegex().Match(input);
        if (!m.Success)
        {
            return false;
        }

        if (!double.TryParse(m.Groups["val"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double val)
            || double.IsNaN(val) || double.IsInfinity(val))
        {
            return false;
        }

        string src = m.Groups["src"].Value.Trim('°').ToLowerInvariant();
        string dst = m.Groups["dst"].Value.Trim('°').ToLowerInvariant();

        // Temperature (°C <-> °F)
        if ((src is "c" or "celsius") && (dst is "f" or "fahrenheit"))
        {
            double outVal = (val * 9.0 / 5.0) + 32.0;
            string num = FormatNumberClean(Math.Round(outVal, 4));
            result = new QuickEvalResult(true, outVal, $"{num} °F", null, $"{val} °C → Độ Fahrenheit", num.Replace(",", string.Empty));
            return true;
        }

        if ((src is "f" or "fahrenheit") && (dst is "c" or "celsius"))
        {
            double outVal = (val - 32.0) * 5.0 / 9.0;
            string num = FormatNumberClean(Math.Round(outVal, 4));
            result = new QuickEvalResult(true, outVal, $"{num} °C", null, $"{val} °F → Độ Celsius", num.Replace(",", string.Empty));
            return true;
        }

        // Data storage (1024 binary scale: B, KB, MB, GB, TB)
        if (TryGetBytesFactor(src, out double srcBytes) && TryGetBytesFactor(dst, out double dstBytes))
        {
            double outVal = (val * srcBytes) / dstBytes;
            string unitUpper = dst.ToUpperInvariant();
            string num = FormatNumberClean(Math.Round(outVal, 6));
            result = new QuickEvalResult(true, outVal, $"{num} {unitUpper}", null, $"Quy đổi dung lượng ({src.ToUpperInvariant()} → {unitUpper}, chuẩn 1024)", num.Replace(",", string.Empty));
            return true;
        }

        // CSS px <-> rem (base 16px)
        if (src == "px" && dst == "rem")
        {
            double outVal = val / 16.0;
            string num = FormatNumberClean(Math.Round(outVal, 6));
            result = new QuickEvalResult(true, outVal, $"{num}rem", null, $"{val}px → CSS rem (chuẩn 1rem = 16px)", $"{num}rem");
            return true;
        }

        if (src == "rem" && dst == "px")
        {
            double outVal = val * 16.0;
            string num = FormatNumberClean(Math.Round(outVal, 4));
            result = new QuickEvalResult(true, outVal, $"{num}px", null, $"{val}rem → CSS px (chuẩn 1rem = 16px)", $"{num}px");
            return true;
        }

        // Length & Weight
        if (TryGetLinearFactor(src, out string srcGroup, out double srcFactor, out _)
            && TryGetLinearFactor(dst, out string dstGroup, out double dstFactor, out string dstDisplay)
            && srcGroup == dstGroup)
        {
            double outVal = (val * srcFactor) / dstFactor;
            string num = FormatNumberClean(Math.Round(outVal, 5));
            result = new QuickEvalResult(true, outVal, $"{num} {dstDisplay}", null, $"Quy đổi đơn vị ({src} → {dstDisplay})", num.Replace(",", string.Empty));
            return true;
        }

        return false;
    }

    private static bool TryGetBytesFactor(string unit, out double bytes)
    {
        switch (unit)
        {
            case "b" or "byte" or "bytes": bytes = 1.0; return true;
            case "kb" or "kib": bytes = 1024.0; return true;
            case "mb" or "mib": bytes = 1024.0 * 1024.0; return true;
            case "gb" or "gib": bytes = 1024.0 * 1024.0 * 1024.0; return true;
            case "tb" or "tib": bytes = 1024.0 * 1024.0 * 1024.0 * 1024.0; return true;
            default: bytes = 0; return false;
        }
    }

    private static bool TryGetLinearFactor(string unit, out string group, out double toBase, out string display)
    {
        switch (unit)
        {
            case "mm": group = "len"; toBase = 0.001; display = "mm"; return true;
            case "cm": group = "len"; toBase = 0.01; display = "cm"; return true;
            case "m": group = "len"; toBase = 1.0; display = "m"; return true;
            case "km": group = "len"; toBase = 1000.0; display = "km"; return true;
            case "in" or "inch" or "inches": group = "len"; toBase = 0.0254; display = "in"; return true;
            case "ft" or "feet": group = "len"; toBase = 0.3048; display = "ft"; return true;
            case "mi" or "mile" or "miles": group = "len"; toBase = 1609.344; display = "mi"; return true;

            case "g" or "gram": group = "wt"; toBase = 0.001; display = "g"; return true;
            case "kg": group = "wt"; toBase = 1.0; display = "kg"; return true;
            case "lb" or "lbs": group = "wt"; toBase = 0.45359237; display = "lb"; return true;
            case "oz": group = "wt"; toBase = 0.0283495231; display = "oz"; return true;

            case "usd" or "eur": group = string.Empty; toBase = 0; display = string.Empty; return false; // Never invent live FX rates!
            default: group = string.Empty; toBase = 0; display = string.Empty; return false;
        }
    }

    private static string NormalizePercentageOfSyntax(string s)
    {
        // Rewrite "<lhs>% of <rhs>" / "<lhs>% cua <rhs>" / "<lhs>% của <rhs>" into "((<lhs>)*0.01)*(<rhs>)"
        string[] markers = ["% of ", "% cua ", "% của "];
        foreach (string marker in markers)
        {
            int idx = s.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx > 0)
            {
                string lhs = s[..idx].Trim();
                string rhs = s[(idx + marker.Length)..].Trim();
                if (lhs.Length > 0 && rhs.Length > 0)
                {
                    return $"(({lhs}) * 0.01) * ({rhs})";
                }
            }
        }

        return s;
    }

    private static bool LooksLikeMathIntent(string s)
    {
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            return s.Length > 2;
        }

        bool hasDigit = false;
        bool hasOperatorOrParen = false;
        for (int i = 0; i < s.Length; i++)
        {
            char ch = s[i];
            if (char.IsAsciiDigit(ch))
            {
                hasDigit = true;
            }
            else if (ch is '+' or '-' or '*' or '/' or '%' or '^' or '(' or ')')
            {
                hasOperatorOrParen = true;
            }
        }

        if (hasDigit && hasOperatorOrParen)
        {
            return true;
        }

        // Also allow standalone shorthand magnitude expansion like "350k" or "2.5tr"
        if (hasDigit && (s.EndsWith("k", StringComparison.OrdinalIgnoreCase)
                         || s.EndsWith("tr", StringComparison.OrdinalIgnoreCase)
                         || s.EndsWith("ty", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    private static string FormatNumberClean(double value)
    {
        if (Math.Abs(value - Math.Round(value)) < 1e-11 && Math.Abs(value) < 1e15)
        {
            return ((long)Math.Round(value)).ToString("#,0", CultureInfo.InvariantCulture);
        }

        return value.ToString("G12", CultureInfo.InvariantCulture);
    }

    private ref struct Parser
    {
        private readonly ReadOnlySpan<char> _text;
        private int _pos;

        public Parser(string text)
        {
            _text = text.AsSpan();
            _pos = 0;
        }

        public bool TryParseFullExpression(out double value)
        {
            if (!TryParseAddSub(0, out value))
            {
                return false;
            }

            SkipWhitespace();
            return _pos == _text.Length;
        }

        private bool TryParseAddSub(int depth, out double value)
        {
            value = 0;
            if (depth > MaxRecursionDepth || !TryParseMulDiv(depth + 1, out value, out _))
            {
                return false;
            }

            while (true)
            {
                SkipWhitespace();
                if (_pos >= _text.Length)
                {
                    break;
                }

                char op = _text[_pos];
                if (op is not ('+' or '-'))
                {
                    break;
                }

                _pos++;
                if (!TryParseMulDiv(depth + 1, out double rhs, out bool rhsWasStandalonePercent))
                {
                    return false;
                }

                // Natural tax/discount arithmetic: "500k + 10%" => 550,000; "1.2tr - 15%" => 1,020,000
                if (rhsWasStandalonePercent)
                {
                    double delta = value * rhs;
                    value = op == '+' ? value + delta : value - delta;
                }
                else
                {
                    value = op == '+' ? value + rhs : value - rhs;
                }
            }

            return true;
        }

        private bool TryParseMulDiv(int depth, out double value, out bool wasStandalonePercent)
        {
            value = 0;
            wasStandalonePercent = false;
            if (depth > MaxRecursionDepth || !TryParsePower(depth + 1, out value, out bool firstPercent))
            {
                return false;
            }

            bool hasBinaryMulDiv = false;
            while (true)
            {
                SkipWhitespace();
                if (_pos >= _text.Length)
                {
                    break;
                }

                char op = _text[_pos];
                if (op is not ('*' or '/' or '%'))
                {
                    break;
                }

                _pos++;
                hasBinaryMulDiv = true;
                if (!TryParsePower(depth + 1, out double rhs, out _))
                {
                    return false;
                }

                if (op is '/' or '%' && Math.Abs(rhs) < 1e-15)
                {
                    return false;
                }

                value = op switch
                {
                    '*' => value * rhs,
                    '/' => value / rhs,
                    _ => value % rhs
                };
            }

            wasStandalonePercent = firstPercent && !hasBinaryMulDiv;
            return true;
        }

        private bool TryParsePower(int depth, out double value, out bool wasPostfixPercent)
        {
            value = 0;
            wasPostfixPercent = false;
            if (depth > MaxRecursionDepth || !TryParseUnary(depth + 1, out value, out wasPostfixPercent))
            {
                return false;
            }

            SkipWhitespace();
            if (_pos < _text.Length && _text[_pos] == '^')
            {
                wasPostfixPercent = false;
                _pos++;
                if (!TryParsePower(depth + 1, out double exponent, out _))
                {
                    return false;
                }

                value = Math.Pow(value, exponent);
            }

            return true;
        }

        private bool TryParseUnary(int depth, out double value, out bool wasPostfixPercent)
        {
            value = 0;
            wasPostfixPercent = false;
            if (depth > MaxRecursionDepth)
            {
                return false;
            }

            SkipWhitespace();
            if (_pos >= _text.Length)
            {
                return false;
            }

            if (_text[_pos] == '+')
            {
                _pos++;
                return TryParseUnary(depth + 1, out value, out wasPostfixPercent);
            }

            if (_text[_pos] == '-')
            {
                _pos++;
                if (!TryParseUnary(depth + 1, out double inner, out wasPostfixPercent))
                {
                    return false;
                }

                value = -inner;
                return true;
            }

            if (!TryParsePrimary(depth + 1, out value))
            {
                return false;
            }

            // Check for postfix percentage '%' (when NOT followed by a binary modulo RHS operand!)
            int savedPos = _pos;
            SkipWhitespace();
            if (_pos < _text.Length && _text[_pos] == '%')
            {
                int afterPercent = _pos + 1;
                while (afterPercent < _text.Length && char.IsWhiteSpace(_text[afterPercent]))
                {
                    afterPercent++;
                }

                // It's a postfix percentage (e.g. "15% * 200", "500k + 10%", "(20%)") if at end or followed by +, -, *, /, ^, )
                bool isPostfix = afterPercent >= _text.Length
                    || _text[afterPercent] is '+' or '-' or '*' or '/' or '^' or ')';

                if (isPostfix)
                {
                    _pos = afterPercent;
                    value *= 0.01;
                    wasPostfixPercent = true;
                    return true;
                }
            }

            _pos = savedPos;
            return true;
        }

        private bool TryParsePrimary(int depth, out double value)
        {
            value = 0;
            SkipWhitespace();
            if (_pos >= _text.Length)
            {
                return false;
            }

            if (_text[_pos] == '(')
            {
                _pos++;
                if (!TryParseAddSub(depth + 1, out value))
                {
                    return false;
                }

                SkipWhitespace();
                if (_pos >= _text.Length || _text[_pos] != ')')
                {
                    return false;
                }

                _pos++;
                return true;
            }

            // Hex literal 0x...
            if (_pos + 2 <= _text.Length
                && _text[_pos] == '0'
                && (_text[_pos + 1] == 'x' || _text[_pos + 1] == 'X'))
            {
                _pos += 2;
                int startHex = _pos;
                while (_pos < _text.Length && Uri.IsHexDigit(_text[_pos]))
                {
                    _pos++;
                }

                if (_pos == startHex)
                {
                    return false;
                }

                if (!ulong.TryParse(_text[startHex.._pos], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong hexVal))
                {
                    return false;
                }

                value = hexVal;
                return true;
            }

            // Number literal (+ optional shorthand suffix k, ng, tr, ty, b)
            if (char.IsAsciiDigit(_text[_pos]) || _text[_pos] == '.')
            {
                int start = _pos;
                Span<char> cleanDigits = stackalloc char[64];
                int len = 0;

                while (_pos < _text.Length)
                {
                    char c = _text[_pos];
                    if (char.IsAsciiDigit(c) || c == '.')
                    {
                        if (len >= cleanDigits.Length) return false;
                        cleanDigits[len++] = c;
                        _pos++;
                    }
                    else if (c == '_')
                    {
                        _pos++;
                    }
                    else
                    {
                        break;
                    }
                }

                if (_pos == start || len == 0)
                {
                    return false;
                }

                if (!double.TryParse(
                        cleanDigits[..len],
                        NumberStyles.Float,
                        CultureInfo.InvariantCulture,
                        out value))
                {
                    return false;
                }

                // Optional magnitude suffix immediately attached to number: k/ng (1e3), tr (1e6), ty/b (1e9)
                if (_pos < _text.Length && char.IsAsciiLetter(_text[_pos]))
                {
                    int sufStart = _pos;
                    while (_pos < _text.Length && char.IsAsciiLetter(_text[_pos]))
                    {
                        _pos++;
                    }

                    string suffix = _text[sufStart.._pos].ToString().ToLowerInvariant();
                    switch (suffix)
                    {
                        case "k" or "ng":
                            value *= 1_000.0;
                            break;
                        case "tr":
                            value *= 1_000_000.0;
                            break;
                        case "ty" or "b":
                            value *= 1_000_000_000.0;
                            break;
                        default:
                            return false;
                    }
                }

                return true;
            }

            // Identifier (constant or function)
            if (char.IsAsciiLetter(_text[_pos]))
            {
                int idStart = _pos;
                while (_pos < _text.Length && char.IsAsciiLetterOrDigit(_text[_pos]))
                {
                    _pos++;
                }

                string ident = _text[idStart.._pos].ToString().ToLowerInvariant();
                if (ident == "pi")
                {
                    value = Math.PI;
                    return true;
                }

                if (ident == "e")
                {
                    value = Math.E;
                    return true;
                }

                SkipWhitespace();
                if (_pos >= _text.Length || _text[_pos] != '(')
                {
                    return false;
                }

                _pos++;
                if (!TryParseAddSub(depth + 1, out double arg))
                {
                    return false;
                }

                SkipWhitespace();
                if (_pos >= _text.Length || _text[_pos] != ')')
                {
                    return false;
                }

                _pos++;
                return TryApplyFunction(ident, arg, out value);
            }

            return false;
        }

        private static bool TryApplyFunction(string fn, double arg, out double result)
        {
            result = 0;
            switch (fn)
            {
                case "sqrt":
                    if (arg < 0) return false;
                    result = Math.Sqrt(arg);
                    return true;
                case "abs":
                    result = Math.Abs(arg);
                    return true;
                case "round":
                    result = Math.Round(arg);
                    return true;
                case "floor":
                    result = Math.Floor(arg);
                    return true;
                case "ceil":
                    result = Math.Ceiling(arg);
                    return true;
                case "sin":
                    result = Math.Sin(arg);
                    return true;
                case "cos":
                    result = Math.Cos(arg);
                    return true;
                case "tan":
                    result = Math.Tan(arg);
                    return true;
                case "ln":
                    if (arg <= 0) return false;
                    result = Math.Log(arg);
                    return true;
                case "log":
                    if (arg <= 0) return false;
                    result = Math.Log10(arg);
                    return true;
                default:
                    return false;
            }
        }

        private void SkipWhitespace()
        {
            while (_pos < _text.Length && char.IsWhiteSpace(_text[_pos]))
            {
                _pos++;
            }
        }
    }
}

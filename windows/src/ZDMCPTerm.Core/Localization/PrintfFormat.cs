using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ZDMCPTerm.Core.Localization;

/// <summary>
/// <c>String(format:)</c> for the specifiers the string tables use: <c>%@</c>, <c>%d</c>/<c>%ld</c>/<c>%lld</c>,
/// <c>%u</c>/<c>%llu</c>, <c>%s</c>, <c>%f</c> with a precision, <c>%%</c>, and positional <c>%1$@</c>.
/// </summary>
public static partial class PrintfFormat
{
    [GeneratedRegex(@"%(?:(?<position>[1-9][0-9]*)\$)?(?<precision>\.[0-9]+)?(?:hh|h|ll|l|q|z|t|j)?(?<conversion>[@dDiuUxXfFeEgGsScC%])")]
    private static partial Regex Specifier();

    /// <summary>The specifiers in order, without positions resolved (what the parity test compares).</summary>
    public static IReadOnlyList<string> Specifiers(string template) =>
        Specifier().Matches(template).Select(m => m.Value).Where(v => v != "%%").ToArray();

    public static string Format(string template, IFormatProvider culture, params object?[] args)
    {
        var next = 0;
        var result = new StringBuilder();
        var last = 0;
        foreach (Match match in Specifier().Matches(template))
        {
            result.Append(template, last, match.Index - last);
            last = match.Index + match.Length;
            var conversion = match.Groups["conversion"].Value[0];
            if (conversion == '%')
            {
                result.Append('%');
                continue;
            }
            var index = match.Groups["position"].Success ? int.Parse(match.Groups["position"].Value, CultureInfo.InvariantCulture) - 1 : next++;
            var arg = index < args.Length ? args[index] : null;
            result.Append(Convert(conversion, match.Groups["precision"].Value, arg, culture));
        }
        result.Append(template, last, template.Length - last);
        return result.ToString();
    }

    private static string Convert(char conversion, string precision, object? arg, IFormatProvider culture) => conversion switch
    {
        '@' or 's' or 'S' => arg switch
        {
            null => "(null)",
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => arg.ToString() ?? "",
        },
        'd' or 'D' or 'i' or 'u' or 'U' => System.Convert.ToInt64(arg ?? 0, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture),
        'x' => System.Convert.ToInt64(arg ?? 0, CultureInfo.InvariantCulture).ToString("x", CultureInfo.InvariantCulture),
        'X' => System.Convert.ToInt64(arg ?? 0, CultureInfo.InvariantCulture).ToString("X", CultureInfo.InvariantCulture),
        'f' or 'F' => System.Convert.ToDouble(arg ?? 0, CultureInfo.InvariantCulture)
            .ToString("F" + (precision.Length > 1 ? precision[1..] : "6"), culture),
        'e' or 'E' or 'g' or 'G' => System.Convert.ToDouble(arg ?? 0, CultureInfo.InvariantCulture).ToString(conversion.ToString(), culture),
        'c' or 'C' => arg is null ? "" : System.Convert.ToChar(arg, CultureInfo.InvariantCulture).ToString(),
        _ => "",
    };
}

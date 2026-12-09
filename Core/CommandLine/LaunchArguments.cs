using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace V12.Core;

/// <summary>
/// Command-line switches for a game. The host parses its process arguments once and
/// publishes the result on <see cref="GameRoot.LaunchArguments"/>, so a gamepak can
/// read its own options without an extra interface or a per-shell parser.
/// <para>
/// Supported forms:
/// <code>
///   --mode host          value form
///   --mode=host          inline form
///   -m host              single dash
///   --host               bare flag, reads as "true"
///   --                   everything after this is positional
/// </code>
/// Names are case insensitive and the leading dashes are stripped, so
/// <c>Get("mode")</c> reads <c>--mode</c>. A token after an option is treated as its
/// value only when it does not itself look like an option.
/// </para>
/// </summary>
public sealed class LaunchArguments
{
    private readonly Dictionary<string, string> _options;
    private readonly List<string> _positional;
    private readonly List<string> _raw;

    private LaunchArguments(
        Dictionary<string, string> options,
        List<string> positional,
        List<string> raw)
    {
        _options = options;
        _positional = positional;
        _raw = raw;
    }

    /// <summary>No arguments at all.</summary>
    public static LaunchArguments Empty { get; } = new(
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
        new List<string>(),
        new List<string>());

    /// <summary>Options by name, without leading dashes.</summary>
    public IReadOnlyDictionary<string, string> Options => _options;

    /// <summary>Arguments that were not attached to an option, in order.</summary>
    public IReadOnlyList<string> Positional => _positional;

    /// <summary>Every token as it was parsed, for logging and diagnostics.</summary>
    public IReadOnlyList<string> Raw => _raw;

    /// <summary>
    /// Parses the arguments of the current process, skipping the executable path.
    /// </summary>
    public static LaunchArguments FromProcess()
    {
        string[] argv = Environment.GetCommandLineArgs();
        return argv.Length <= 1
            ? Empty
            : Parse(argv.Skip(1));
    }

    /// <summary>Parses a token sequence that does not include the executable path.</summary>
    public static LaunchArguments Parse(IEnumerable<string>? args)
    {
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var positional = new List<string>();
        var raw = new List<string>();

        if (args is null)
            return Empty;

        var tokens = args.ToList();
        bool positionalOnly = false;

        for (int i = 0; i < tokens.Count; i++)
        {
            string token = tokens[i] ?? string.Empty;
            raw.Add(token);

            if (positionalOnly)
            {
                positional.Add(token);
                continue;
            }

            if (token == "--")
            {
                positionalOnly = true;
                continue;
            }

            if (!TryGetOptionName(token, out string name))
            {
                positional.Add(token);
                continue;
            }

            int equals = name.IndexOf('=');
            if (equals >= 0)
            {
                string inlineName = name[..equals];
                string inlineValue = name[(equals + 1)..];
                if (inlineName.Length > 0)
                {
                    options[inlineName] = inlineValue;
                    continue;
                }
            }

            if (i + 1 < tokens.Count && !LooksLikeOption(tokens[i + 1]))
            {
                string value = tokens[++i] ?? string.Empty;
                raw.Add(value);
                options[name] = value;
            }
            else
            {
                options[name] = "true";
            }
        }

        return new LaunchArguments(options, positional, raw);
    }

    public bool Has(string name) => _options.ContainsKey(Normalize(name));

    public bool TryGet(string name, out string value)
        => _options.TryGetValue(Normalize(name), out value!);

    /// <summary>Reads an option, or <paramref name="fallback"/> when it is absent.</summary>
    public string? Get(string name, string? fallback = null)
        => _options.TryGetValue(Normalize(name), out string? value) ? value : fallback;

    public int GetInt(string name, int fallback = 0)
        => _options.TryGetValue(Normalize(name), out string? value) &&
           int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : fallback;

    public float GetFloat(string name, float fallback = 0f)
        => _options.TryGetValue(Normalize(name), out string? value) &&
           float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed)
            ? parsed
            : fallback;

    /// <summary>
    /// Reads a boolean option. A bare flag is true. Present values accept
    /// true/false, 1/0, yes/no and on/off.
    /// </summary>
    public bool GetBool(string name, bool fallback = false)
    {
        if (!_options.TryGetValue(Normalize(name), out string? value))
            return fallback;

        if (string.IsNullOrWhiteSpace(value))
            return true;

        return value.Trim().ToLowerInvariant() switch
        {
            "true" or "1" or "yes" or "on" => true,
            "false" or "0" or "no" or "off" => false,
            _ => fallback,
        };
    }

    /// <summary>Rebuilds a readable command line, useful for a startup log line.</summary>
    public override string ToString()
    {
        if (_raw.Count == 0)
            return string.Empty;

        var builder = new StringBuilder();
        foreach (string token in _raw)
        {
            if (builder.Length > 0)
                builder.Append(' ');

            if (token.Length == 0 || token.Contains(' ') || token.Contains('"'))
            {
                builder.Append('"').Append(token.Replace("\"", "\\\"")).Append('"');
            }
            else
            {
                builder.Append(token);
            }
        }

        return builder.ToString();
    }

    private static string Normalize(string name)
    {
        if (string.IsNullOrEmpty(name))
            return string.Empty;

        return name.TrimStart('-').Trim();
    }

    private static bool TryGetOptionName(string token, out string name)
    {
        name = string.Empty;

        if (token.Length < 2 || token[0] != '-')
            return false;

        // A lone "-" is a positional convention for stdin/data, not an option.
        if (token.Length == 1)
            return false;

        name = token.TrimStart('-');
        return name.Length > 0;
    }

    private static bool LooksLikeOption(string? token)
    {
        if (string.IsNullOrEmpty(token))
            return false;

        if (token[0] != '-' || token.Length == 1)
            return false;

        // A negative number is a value, not a switch.
        if (token.Length > 1 && (char.IsDigit(token[1]) || token[1] == '.'))
            return false;

        return true;
    }
}

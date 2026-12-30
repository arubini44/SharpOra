// File syntax as read by python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/base/parsers.pyx (TnsnamesFileParser) and
//   src/oracledb/impl/base/connect_params.pyx (TnsnamesFileReader)
// Copyright (c) 2021, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace SharpOra.Internal;

/// <summary>
/// Looks up connect aliases in <c>tnsnames.ora</c>. The file is read again for
/// every physical connection, so that changes are seen without a restart.
/// </summary>
internal static class TnsNames
{
    private const string FileName = "tnsnames.ora";

    /// <summary>
    /// True when a Data Source can be an alias: a plain name, without the
    /// characters that make it an EZConnect string or a connect descriptor.
    /// </summary>
    public static bool IsAliasSyntax(string dataSource) => dataSource.Length > 0 && dataSource.AsSpan().IndexOfAny("()=/:?,[]\"' \t\r\n") < 0;

    /// <summary>
    /// The connect string of an alias, or null. In that case <paramref name="outcome"/>
    /// says where it was looked for, for the error message.
    /// </summary>
    /// <param name="alias">The name to look up; case does not matter.</param>
    /// <param name="directory">The directory given by the application, or null for the ones of the environment.</param>
    /// <param name="outcome">The file that was read, or why there was none.</param>
    /// <exception cref="ArgumentException">The application gave a directory that has no readable tnsnames.ora.</exception>
    public static string? Find(string alias, string? directory, out string outcome)
    {
        bool isExplicit = !string.IsNullOrWhiteSpace(directory);
        directory = isExplicit ? directory!.Trim() : FindDirectory();
        if (directory is null)
        {
            outcome = $"no {FileName} was found: set the connection string keyword 'Tns Admin' or the environment variable TNS_ADMIN to its directory";
            return null;
        }
        var path = Path.Combine(directory, FileName);
        if (!TryRead(path, out var text, out var error))
        {
            if (isExplicit)
                throw new ArgumentException($"Cannot read '{path}', given by 'Tns Admin': {error}");
            outcome = $"'{path}' cannot be read: {error}";
            return null;
        }
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        AddEntries(path, text, entries, [Path.GetFullPath(path)]);
        outcome = $"it is not an alias in '{path}'";

        // sqlnet.ora may name the domain of the aliases written without one
        if (!alias.Contains('.', StringComparison.Ordinal)
            && TryRead(Path.Combine(directory, "sqlnet.ora"), out var sqlnet, out _)
            && Parse(sqlnet).LastOrDefault(e => e.Names.Contains("NAMES.DEFAULT_DOMAIN", StringComparer.OrdinalIgnoreCase)).Value is { } domain
            && entries.TryGetValue($"{alias}.{domain.Trim('"', '(', ')', ' ')}", out var qualified))
            return qualified;
        return entries.GetValueOrDefault(alias);
    }

    /// <summary>The first directory of the environment that has a tnsnames.ora, in the order used by Oracle's clients.</summary>
    private static string? FindDirectory()
    {
        if (Environment.GetEnvironmentVariable("TNS_ADMIN") is { } tnsAdmin && Exists(tnsAdmin))
            return tnsAdmin;
        if (Environment.GetEnvironmentVariable("ORACLE_HOME") is { Length: > 0 } home && Path.Combine(home, "network", "admin") is var admin && Exists(admin))
            return admin;
        return null;

        static bool Exists(string directory) => !string.IsNullOrWhiteSpace(directory) && File.Exists(Path.Combine(directory, FileName));
    }

    private static bool TryRead(string path, [NotNullWhen(true)] out string? text, [NotNullWhen(false)] out string? error)
    {
        try
        {
            text = File.ReadAllText(path);
            error = null;
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            text = null;
            error = e.Message;
            return false;
        }
    }

    private static void AddEntries(string path, string text, Dictionary<string, string> entries, HashSet<string> filesRead)
    {
        foreach (var (names, value) in Parse(text))
        {
            if (names is [var single] && string.Equals(single, "IFILE", StringComparison.OrdinalIgnoreCase))
            {
                // a file that is missing, or that includes itself, does not make the other aliases unusable
                var included = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path) ?? "", value.Trim('"')));
                if (filesRead.Add(included) && TryRead(included, out var includedText, out _))
                    AddEntries(included, includedText, entries, filesRead);
                continue;
            }
            foreach (var name in names)
                entries[name] = value;
        }
    }

    /// <summary>
    /// Splits a file into its "name[, name] = value" entries. A value ends
    /// with the line, or when all of its parentheses are closed. Text that
    /// cannot be understood is skipped, as Oracle's drivers do.
    /// </summary>
    private static IEnumerable<(string[] Names, string Value)> Parse(string text)
    {
        int pos = 0;
        while (pos < text.Length)
        {
            var key = ParseKey(text, ref pos);
            if (key is null)
                yield break;
            var value = ParseValue(text, ref pos);
            if (value.Length == 0)
                continue;
            var names = key.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < names.Length; i++)
            {
                // a line that is not an entry may come before the name
                int line = names[i].LastIndexOfAny(['\r', '\n']);
                names[i] = names[i][(line + 1)..].TrimStart();
            }
            yield return (names, value);
        }
    }

    private static string? ParseKey(string text, ref int pos)
    {
        int start = -1;
        while (pos < text.Length)
        {
            char c = text[pos];
            if (c is '(' or ')' or '#' || (c == '=' && start < 0))
            {
                SkipLine(text, ref pos);
                start = -1;
            }
            else if (c == '=')
            {
                return text[start..pos++];
            }
            else
            {
                if (start < 0 && !char.IsWhiteSpace(c))
                    start = pos;
                pos++;
            }
        }
        return null;
    }

    private static string ParseValue(string text, ref int pos)
    {
        var value = new StringBuilder();
        int depth = 0;
        bool quoted = false;
        while (pos < text.Length)
        {
            char c = text[pos];
            if (c == '#' && !quoted)
            {
                SkipLine(text, ref pos);
                if (value.Length > 0 && depth == 0)
                    break;
                continue;
            }
            pos++;
            if (value.Length == 0 && char.IsWhiteSpace(c))
                continue;
            if (c is '\r' or '\n')
            {
                if (depth == 0)
                    break;
                quoted = false;
            }
            value.Append(c);
            if (c == '"')
                quoted = !quoted;
            else if (c == '(' && !quoted)
                depth++;
            else if (c == ')' && !quoted && --depth <= 0)
                break;
        }
        return value.ToString().Trim();
    }

    private static void SkipLine(string text, ref int pos)
    {
        while (pos < text.Length && text[pos] is not ('\r' or '\n'))
            pos++;
        while (pos < text.Length && char.IsWhiteSpace(text[pos]))
            pos++;
    }
}

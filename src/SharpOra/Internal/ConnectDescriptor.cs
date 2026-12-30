// Connect string handling modelled on python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/base/connect_params.pyx (build_connect_string) and
//   src/oracledb/impl/base/parsers.pyx; syntax per the Oracle Net Services
//   reference (EZConnect and connect descriptors).
// Copyright (c) 2021, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Globalization;
using System.Text;

namespace SharpOra.Internal;

internal sealed class NetAddress
{
    public string Protocol { get; set; } = "tcp";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 1521;
}

/// <summary>
/// A parsed connect descriptor: the list of addresses to try and the
/// CONNECT_DATA identifying the service.
/// </summary>
internal sealed class ConnectDescriptor
{
    public const int DefaultSdu = 8192;

    public List<NetAddress> Addresses { get; } = [];
    public string? ServiceName { get; set; }
    public string? Sid { get; set; }
    public string? InstanceName { get; set; }
    public string? ServerType { get; set; }
    public int Sdu { get; set; } = DefaultSdu;
    public int ExpireTime { get; set; }
    public int RetryCount { get; set; }
    public int RetryDelay { get; set; } = 1;
    public TimeSpan? TransportConnectTimeout { get; set; }
    public bool LoadBalance { get; set; }

    /// <summary>Why a name that looks like an alias of tnsnames.ora was taken as a host; null in all other cases.</summary>
    public string? NotAnAlias { get; private set; }

    /// <summary>
    /// The descriptor of a "Data Source" value: an alias of tnsnames.ora or
    /// what <see cref="Parse"/> accepts. Like Oracle's clients with their
    /// default settings, a plain name that is not an alias is a host.
    /// </summary>
    /// <param name="dataSource">The value of the connection string.</param>
    /// <param name="tnsAdmin">The directory of tnsnames.ora, if the application gave one.</param>
    public static ConnectDescriptor Resolve(string dataSource, string? tnsAdmin)
    {
        var name = dataSource.Trim();
        if (!TnsNames.IsAliasSyntax(name))
            return Parse(dataSource);
        if (TnsNames.Find(name, tnsAdmin, out var outcome) is not { } connectString)
        {
            var host = Parse(name);
            host.NotAnAlias = outcome;
            return host;
        }
        try
        {
            return Parse(connectString);
        }
        catch (ArgumentException e)
        {
            throw new ArgumentException($"The alias '{name}' of tnsnames.ora is not valid: {e.Message}", e);
        }
        catch (NotSupportedException e)
        {
            throw new NotSupportedException($"The alias '{name}' of tnsnames.ora cannot be used: {e.Message}", e);
        }
    }

    /// <summary>
    /// Parses an EZConnect string
    /// (<c>[//]host[:port][/service_name][:server][/instance_name]</c>) or a
    /// full connect descriptor beginning with '('.
    /// </summary>
    public static ConnectDescriptor Parse(string dataSource)
    {
        ArgumentNullException.ThrowIfNull(dataSource);
        var text = dataSource.Trim();
        if (text.Length == 0)
            throw new ArgumentException("The Data Source is empty.");
        if (text[0] == '(')
            return ParseDescriptor(text);
        return ParseEzConnect(text);
    }

    private static ConnectDescriptor ParseEzConnect(string text)
    {
        var d = new ConnectDescriptor();
        string protocol = "tcp";
        int schemeEnd = text.IndexOf("://", StringComparison.Ordinal);
        if (schemeEnd > 0)
        {
            protocol = text[..schemeEnd].ToLowerInvariant();
            text = text[(schemeEnd + 3)..];
        }
        else if (text.StartsWith("//", StringComparison.Ordinal))
        {
            text = text[2..];
        }
        if (protocol != "tcp")
            throw new NotSupportedException($"Protocol '{protocol}' is not supported (only TCP is currently implemented).");

        // EZConnect Plus parameters after '?' (key=value&...)
        int q = text.IndexOf('?');
        string? query = null;
        if (q >= 0)
        {
            query = text[(q + 1)..];
            text = text[..q];
        }

        string hostPart;
        string? rest = null;
        if (text.StartsWith('['))
        {
            int close = text.IndexOf(']');
            if (close < 0)
                throw new ArgumentException($"Invalid EZConnect string '{text}': missing ']'.");
            hostPart = text[..(close + 1)];
            rest = text[(close + 1)..];
        }
        else
        {
            int slash = text.IndexOf('/');
            int colon = text.IndexOf(':');
            int end = text.Length;
            if (slash >= 0)
                end = slash;
            if (colon >= 0 && colon < end)
                end = colon;
            hostPart = text[..end];
            rest = text[end..];
        }

        int port = 1521;
        if (rest.StartsWith(':'))
        {
            int slash = rest.IndexOf('/');
            var portText = slash >= 0 ? rest[1..slash] : rest[1..];
            if (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port <= 0 || port > 65535)
                throw new ArgumentException($"Invalid port '{portText}' in Data Source.");
            rest = slash >= 0 ? rest[slash..] : "";
        }
        if (rest.StartsWith('/'))
        {
            rest = rest[1..];
            // service_name[:server][/instance_name]
            string service = rest;
            int slash = service.IndexOf('/');
            if (slash >= 0)
            {
                d.InstanceName = service[(slash + 1)..];
                service = service[..slash];
            }
            int colon = service.IndexOf(':');
            if (colon >= 0)
            {
                d.ServerType = service[(colon + 1)..].ToLowerInvariant();
                service = service[..colon];
            }
            if (service.Length > 0)
                d.ServiceName = service;
        }
        else if (rest.Length > 0)
        {
            throw new ArgumentException($"Invalid EZConnect string '{text}'.");
        }

        var host = hostPart.Trim('[', ']');
        if (host.Length == 0)
            throw new ArgumentException("The Data Source does not specify a host.");
        foreach (var h in host.Split(','))
            d.Addresses.Add(new NetAddress { Protocol = protocol, Host = h.Trim(), Port = port });

        if (query is not null)
        {
            foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0)
                    continue;
                d.ApplyParameter(pair[..eq].Trim(), pair[(eq + 1)..].Trim());
            }
        }
        return d;
    }

    private void ApplyParameter(string key, string value)
    {
        switch (key.ToUpperInvariant())
        {
            case "SDU":
                Sdu = ParseInt(key, value);
                break;
            case "EXPIRE_TIME":
                ExpireTime = ParseInt(key, value);
                break;
            case "RETRY_COUNT":
                RetryCount = ParseInt(key, value);
                break;
            case "RETRY_DELAY":
                RetryDelay = ParseInt(key, value);
                break;
            case "CONNECT_TIMEOUT":
            case "TRANSPORT_CONNECT_TIMEOUT":
                TransportConnectTimeout = ParseDuration(value);
                break;
        }
    }

    private static int ParseInt(string key, string value)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
            throw new ArgumentException($"Invalid value '{value}' for {key} in Data Source.");
        return result;
    }

    private static TimeSpan ParseDuration(string value)
    {
        value = value.Trim().ToLowerInvariant();
        double factor = 1;
        if (value.EndsWith("ms", StringComparison.Ordinal))
        {
            factor = 0.001;
            value = value[..^2];
        }
        else if (value.EndsWith("min", StringComparison.Ordinal))
        {
            factor = 60;
            value = value[..^3];
        }
        else if (value.EndsWith("sec", StringComparison.Ordinal))
        {
            value = value[..^3];
        }
        if (!double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds))
            throw new ArgumentException($"Invalid duration '{value}' in Data Source.");
        return TimeSpan.FromSeconds(seconds * factor);
    }

    // ------------------------------------------------------------------
    // (KEY=VALUE) descriptor parsing
    // ------------------------------------------------------------------

    private sealed class Node
    {
        public string Name = "";
        public string? Value;
        public List<Node> Children { get; } = [];

        public Node? Child(string name) => Children.FirstOrDefault(c => c.Name == name);

        public IEnumerable<Node> All(string name) => Children.Where(c => c.Name == name);

        public string? ChildValue(string name) => Child(name)?.Value;
    }

    private static ConnectDescriptor ParseDescriptor(string text)
    {
        int pos = 0;
        var root = ParseNode(text, ref pos);
        SkipWhitespace(text, ref pos);
        if (pos != text.Length)
            throw new ArgumentException("Invalid connect descriptor: unexpected text after the closing parenthesis.");

        Node description = root.Name switch
        {
            "DESCRIPTION" => root,
            "DESCRIPTION_LIST" => root.Child("DESCRIPTION") ?? throw new ArgumentException("DESCRIPTION_LIST contains no DESCRIPTION."),
            "ADDRESS" or "ADDRESS_LIST" => new Node { Name = "DESCRIPTION", Children = { root } },
            _ => throw new ArgumentException($"Invalid connect descriptor: unexpected keyword {root.Name}."),
        };

        var d = new ConnectDescriptor();
        foreach (var child in description.Children)
        {
            if (child.Value is not null)
                d.ApplyParameter(child.Name, child.Value);
        }
        d.LoadBalance = IsOn(description, "LOAD_BALANCE");

        string? localProtocol = null;
        foreach (var node in description.Children)
        {
            if (node.Name == "ADDRESS")
            {
                AddAddress(node);
            }
            else if (node.Name == "ADDRESS_LIST")
            {
                d.LoadBalance |= IsOn(node, "LOAD_BALANCE");
                foreach (var a in node.All("ADDRESS"))
                    AddAddress(a);
            }
        }
        if (d.Addresses.Count == 0)
        {
            throw localProtocol is null
                ? new ArgumentException("The connect descriptor does not contain any ADDRESS.")
                : new NotSupportedException($"Protocol '{localProtocol}' is not supported (only TCP is currently implemented).");
        }

        var cd = description.Child("CONNECT_DATA");
        if (cd is not null)
        {
            d.ServiceName = cd.ChildValue("SERVICE_NAME");
            d.Sid = cd.ChildValue("SID");
            d.InstanceName = cd.ChildValue("INSTANCE_NAME");
            d.ServerType = cd.ChildValue("SERVER")?.ToLowerInvariant();
        }
        return d;

        // Files written by Oracle's tools often list an address for clients on
        // the same machine first; those clients can use the TCP one as well.
        void AddAddress(Node node)
        {
            if (node.ChildValue("PROTOCOL")?.ToLowerInvariant() is ("ipc" or "beq" or "nmp") and var protocol)
                localProtocol = protocol;
            else
                d.Addresses.Add(ParseAddress(node));
        }
    }

    private static bool IsOn(Node node, string name) => node.ChildValue(name)?.ToUpperInvariant() is "ON" or "YES" or "TRUE";

    private static NetAddress ParseAddress(Node node)
    {
        var protocol = (node.ChildValue("PROTOCOL") ?? "tcp").ToLowerInvariant();
        if (protocol != "tcp")
            throw new NotSupportedException($"Protocol '{protocol}' is not supported (only TCP is currently implemented).");
        var host = node.ChildValue("HOST") ?? throw new ArgumentException("An ADDRESS in the connect descriptor has no HOST.");
        int port = 1521;
        var portText = node.ChildValue("PORT");
        if (portText is not null && (!int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port) || port <= 0 || port > 65535))
            throw new ArgumentException($"Invalid PORT '{portText}' in connect descriptor.");
        return new NetAddress { Protocol = protocol, Host = host, Port = port };
    }

    private static void SkipWhitespace(string text, ref int pos)
    {
        while (pos < text.Length && char.IsWhiteSpace(text[pos]))
            pos++;
    }

    private static Node ParseNode(string text, ref int pos)
    {
        SkipWhitespace(text, ref pos);
        if (pos >= text.Length || text[pos] != '(')
            throw new ArgumentException($"Invalid connect descriptor: '(' expected at position {pos}.");
        pos++;
        SkipWhitespace(text, ref pos);
        int start = pos;
        while (pos < text.Length && text[pos] != '=' && text[pos] != ')' && text[pos] != '(')
            pos++;
        if (pos >= text.Length || text[pos] != '=')
            throw new ArgumentException($"Invalid connect descriptor: '=' expected at position {pos}.");
        var node = new Node { Name = text[start..pos].Trim().ToUpperInvariant() };
        pos++; // '='
        SkipWhitespace(text, ref pos);
        if (pos < text.Length && text[pos] == '(')
        {
            while (true)
            {
                SkipWhitespace(text, ref pos);
                if (pos >= text.Length)
                    throw new ArgumentException("Invalid connect descriptor: missing ')'.");
                if (text[pos] == ')')
                {
                    pos++;
                    break;
                }
                node.Children.Add(ParseNode(text, ref pos));
            }
        }
        else
        {
            var sb = new StringBuilder();
            bool quoted = pos < text.Length && text[pos] == '"';
            if (quoted)
            {
                pos++;
                while (pos < text.Length && text[pos] != '"')
                    sb.Append(text[pos++]);
                pos++;
                SkipWhitespace(text, ref pos);
            }
            else
            {
                while (pos < text.Length && text[pos] != ')')
                    sb.Append(text[pos++]);
            }
            if (pos >= text.Length || text[pos] != ')')
                throw new ArgumentException("Invalid connect descriptor: missing ')'.");
            pos++;
            node.Value = quoted ? sb.ToString() : sb.ToString().Trim();
        }
        return node;
    }

    // ------------------------------------------------------------------
    // building the string sent in the CONNECT packet
    // ------------------------------------------------------------------

    /// <summary>
    /// Builds the connect string for one address, including the CID data
    /// that identifies the client program to the listener.
    /// </summary>
    public string BuildConnectString(NetAddress address, string program, string machine, string osUser, string connectionId)
    {
        var sb = new StringBuilder("(DESCRIPTION=");
        if (ExpireTime != 0)
            sb.Append("(EXPIRE_TIME=").Append(ExpireTime.ToString(CultureInfo.InvariantCulture)).Append(')');
        if (Sdu != DefaultSdu)
            sb.Append("(SDU=").Append(Sdu.ToString(CultureInfo.InvariantCulture)).Append(')');
        sb.Append("(ADDRESS=(PROTOCOL=").Append(address.Protocol)
          .Append(")(HOST=").Append(address.Host)
          .Append(")(PORT=").Append(address.Port.ToString(CultureInfo.InvariantCulture)).Append("))");
        sb.Append("(CONNECT_DATA=");
        if (ServiceName is not null)
            sb.Append("(SERVICE_NAME=").Append(ServiceName).Append(')');
        if (InstanceName is not null)
            sb.Append("(INSTANCE_NAME=").Append(InstanceName).Append(')');
        else if (Sid is not null)
            sb.Append("(SID=").Append(Sid).Append(')');
        if (ServerType is not null)
            sb.Append("(SERVER=").Append(ServerType).Append(')');
        sb.Append("(CID=(PROGRAM=").Append(Sanitize(program))
          .Append(")(HOST=").Append(Sanitize(machine))
          .Append(")(USER=").Append(Sanitize(osUser)).Append("))");
        sb.Append("(CONNECTION_ID=").Append(connectionId).Append(')');
        sb.Append("))");
        return sb.ToString();
    }

    /// <summary>Removes characters that would break the descriptor syntax.</summary>
    private static string Sanitize(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (char c in value)
        {
            if (c is '(' or ')' or '=' or '\\' or '"' or '\'' || char.IsControl(c))
                continue;
            sb.Append(c);
        }
        return sb.ToString();
    }
}

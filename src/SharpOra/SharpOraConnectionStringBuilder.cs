using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace SharpOra;

/// <summary>
/// Builds and parses SharpOra connection strings. Keywords follow ODP.NET:
/// <c>Data Source</c>, <c>User Id</c>, <c>Password</c>, <c>Pooling</c>,
/// <c>Min Pool Size</c>, <c>Max Pool Size</c>, <c>Connection Timeout</c>,
/// <c>Connection Lifetime</c>, <c>Statement Cache Size</c>, <c>DBA Privilege</c>.
/// </summary>
public sealed class SharpOraConnectionStringBuilder : DbConnectionStringBuilder
{
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Data Source"] = DataSourceKey,
        ["DataSource"] = DataSourceKey,
        ["Server"] = DataSourceKey,
        ["DSN"] = DataSourceKey,
        ["User Id"] = UserIdKey,
        ["UserId"] = UserIdKey,
        ["User"] = UserIdKey,
        ["UID"] = UserIdKey,
        ["User Name"] = UserIdKey,
        ["Username"] = UserIdKey,
        ["Password"] = PasswordKey,
        ["PWD"] = PasswordKey,
        ["Pooling"] = PoolingKey,
        ["Min Pool Size"] = MinPoolSizeKey,
        ["MinPoolSize"] = MinPoolSizeKey,
        ["Max Pool Size"] = MaxPoolSizeKey,
        ["MaxPoolSize"] = MaxPoolSizeKey,
        ["Connection Timeout"] = ConnectionTimeoutKey,
        ["Connect Timeout"] = ConnectionTimeoutKey,
        ["Timeout"] = ConnectionTimeoutKey,
        ["Connection Lifetime"] = ConnectionLifetimeKey,
        ["Connection Idle Timeout"] = ConnectionIdleTimeoutKey,
        ["Statement Cache Size"] = StatementCacheSizeKey,
        ["DBA Privilege"] = DbaPrivilegeKey,
        ["Persist Security Info"] = PersistSecurityInfoKey,
        ["Validate Connection"] = ValidateConnectionKey,
    };

    private const string DataSourceKey = "Data Source";
    private const string UserIdKey = "User Id";
    private const string PasswordKey = "Password";
    private const string PoolingKey = "Pooling";
    private const string MinPoolSizeKey = "Min Pool Size";
    private const string MaxPoolSizeKey = "Max Pool Size";
    private const string ConnectionTimeoutKey = "Connection Timeout";
    private const string ConnectionLifetimeKey = "Connection Lifetime";
    private const string ConnectionIdleTimeoutKey = "Connection Idle Timeout";
    private const string StatementCacheSizeKey = "Statement Cache Size";
    private const string DbaPrivilegeKey = "DBA Privilege";
    private const string PersistSecurityInfoKey = "Persist Security Info";
    private const string ValidateConnectionKey = "Validate Connection";

    /// <summary>Creates an empty builder.</summary>
    public SharpOraConnectionStringBuilder()
    {
    }

    /// <summary>Creates a builder from a connection string.</summary>
    public SharpOraConnectionStringBuilder(string? connectionString)
    {
        ConnectionString = connectionString ?? string.Empty;
    }

    /// <inheritdoc />
    [AllowNull]
    public override object this[string keyword]
    {
        get => base[Normalize(keyword)];
        set
        {
            var key = Normalize(keyword);
            if (value is null)
            {
                base.Remove(key);
                return;
            }
            Validate(key, value);
            base[key] = value;
        }
    }

    /// <inheritdoc />
    public override bool ContainsKey(string keyword) => base.ContainsKey(Normalize(keyword));

    /// <inheritdoc />
    public override bool Remove(string keyword) => base.Remove(Normalize(keyword));

    /// <inheritdoc />
    public override bool TryGetValue(string keyword, [NotNullWhen(true)] out object? value) =>
        base.TryGetValue(Normalize(keyword), out value);

    private static string Normalize(string keyword)
    {
        ArgumentNullException.ThrowIfNull(keyword);
        if (Aliases.TryGetValue(keyword.Trim(), out var canonical))
            return canonical;
        throw new ArgumentException($"Keyword not supported: '{keyword}'.", nameof(keyword));
    }

    private static void Validate(string key, object value)
    {
        switch (key)
        {
            case PoolingKey:
            case PersistSecurityInfoKey:
            case ValidateConnectionKey:
                ToBool(key, value);
                break;
            case MinPoolSizeKey:
            case MaxPoolSizeKey:
            case ConnectionTimeoutKey:
            case ConnectionLifetimeKey:
            case ConnectionIdleTimeoutKey:
            case StatementCacheSizeKey:
                if (ToInt(key, value) < 0)
                    throw new ArgumentException($"'{key}' must not be negative.");
                break;
            case DbaPrivilegeKey:
                var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim().ToUpperInvariant();
                if (text is not ("" or "SYSDBA" or "SYSOPER"))
                    throw new ArgumentException($"Invalid value '{value}' for '{key}': expected SYSDBA or SYSOPER.");
                break;
        }
    }

    private static bool ToBool(string key, object value)
    {
        if (value is bool b)
            return b;
        var text = Convert.ToString(value, CultureInfo.InvariantCulture)?.Trim();
        return text?.ToUpperInvariant() switch
        {
            "TRUE" or "YES" or "1" => true,
            "FALSE" or "NO" or "0" => false,
            _ => throw new ArgumentException($"Invalid boolean value '{value}' for '{key}'."),
        };
    }

    private static int ToInt(string key, object value)
    {
        if (value is int i)
            return i;
        if (!int.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Integer, CultureInfo.InvariantCulture, out int result))
            throw new ArgumentException($"Invalid integer value '{value}' for '{key}'.");
        return result;
    }

    private string GetString(string key) => base.TryGetValue(key, out var v) ? Convert.ToString(v, CultureInfo.InvariantCulture) ?? "" : "";

    private int GetInt(string key, int defaultValue) => base.TryGetValue(key, out var v) ? ToInt(key, v) : defaultValue;

    private bool GetBool(string key, bool defaultValue) => base.TryGetValue(key, out var v) ? ToBool(key, v) : defaultValue;

    /// <summary>
    /// The database to connect to: EZConnect (<c>host[:port]/service_name</c>)
    /// or a full connect descriptor (<c>(DESCRIPTION=(ADDRESS=...)(CONNECT_DATA=...))</c>).
    /// </summary>
    public string DataSource
    {
        get => GetString(DataSourceKey);
        set => this[DataSourceKey] = value;
    }

    /// <summary>The database user.</summary>
    public string UserId
    {
        get => GetString(UserIdKey);
        set => this[UserIdKey] = value;
    }

    /// <summary>The password of the database user.</summary>
    public string Password
    {
        get => GetString(PasswordKey);
        set => this[PasswordKey] = value;
    }

    /// <summary>Whether connections are pooled (default true).</summary>
    public bool Pooling
    {
        get => GetBool(PoolingKey, true);
        set => this[PoolingKey] = value;
    }

    /// <summary>Minimum number of connections kept in the pool (default 1).</summary>
    public int MinPoolSize
    {
        get => GetInt(MinPoolSizeKey, 1);
        set => this[MinPoolSizeKey] = value;
    }

    /// <summary>Maximum number of connections in the pool (default 100).</summary>
    public int MaxPoolSize
    {
        get => GetInt(MaxPoolSizeKey, 100);
        set => this[MaxPoolSizeKey] = value;
    }

    /// <summary>Seconds to wait for a connection (TCP connect and logon, or a free pooled connection). Default 15.</summary>
    public int ConnectionTimeout
    {
        get => GetInt(ConnectionTimeoutKey, 15);
        set => this[ConnectionTimeoutKey] = value;
    }

    /// <summary>Maximum lifetime in seconds of a pooled connection (0 = unlimited).</summary>
    public int ConnectionLifetime
    {
        get => GetInt(ConnectionLifetimeKey, 0);
        set => this[ConnectionLifetimeKey] = value;
    }

    /// <summary>Seconds after which idle pooled connections above the minimum are closed (default 300).</summary>
    public int ConnectionIdleTimeout
    {
        get => GetInt(ConnectionIdleTimeoutKey, 300);
        set => this[ConnectionIdleTimeoutKey] = value;
    }

    /// <summary>Number of parsed statements cached per connection (default 20, 0 disables the cache).</summary>
    public int StatementCacheSize
    {
        get => GetInt(StatementCacheSizeKey, 20);
        set => this[StatementCacheSizeKey] = value;
    }

    /// <summary>Administrative privilege: SYSDBA or SYSOPER (empty for a normal session).</summary>
    public string DbaPrivilege
    {
        get => GetString(DbaPrivilegeKey);
        set => this[DbaPrivilegeKey] = value;
    }

    /// <summary>When false (the default) the password is removed from <see cref="SharpOraConnection.ConnectionString"/> after opening.</summary>
    public bool PersistSecurityInfo
    {
        get => GetBool(PersistSecurityInfoKey, false);
        set => this[PersistSecurityInfoKey] = value;
    }

    /// <summary>When true, a pooled connection is pinged before being handed out (default false).</summary>
    public bool ValidateConnection
    {
        get => GetBool(ValidateConnectionKey, false);
        set => this[ValidateConnectionKey] = value;
    }

    /// <summary>Returns the connection string with the password masked.</summary>
    public override string ToString()
    {
        if (!ContainsKey(PasswordKey))
            return ConnectionString;
        var copy = new SharpOraConnectionStringBuilder(ConnectionString);
        copy.Remove(PasswordKey);
        return copy.ConnectionString;
    }

    internal string ConnectionStringWithoutPassword()
    {
        var copy = new SharpOraConnectionStringBuilder(ConnectionString);
        copy.Remove(PasswordKey);
        return copy.ConnectionString;
    }
}

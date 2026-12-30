using SharpOra.Internal.Protocol;

namespace SharpOra.Internal;

/// <summary>
/// The parsed values of a connection string. Immutable, so that every
/// connection of a pool shares one instance instead of parsing the text again.
/// </summary>
internal sealed class ConnectionSettings
{
    public static readonly ConnectionSettings Empty = new(string.Empty);

    public ConnectionSettings(string connectionString)
    {
        var builder = new SharpOraConnectionStringBuilder(connectionString);
        ConnectionString = connectionString;
        ConnectionStringWithoutPassword = builder.ConnectionStringWithoutPassword();
        // what SharpOraConnection.ConnectionString returns once the connection has been opened
        PublicConnectionString = builder.PersistSecurityInfo || !builder.ContainsKey("Password")
            ? connectionString
            : ConnectionStringWithoutPassword;
        DataSource = builder.DataSource;
        TnsAdmin = builder.TnsAdmin;
        UserId = builder.UserId;
        Password = builder.Password;
        Pooling = builder.Pooling;
        MinPoolSize = builder.MinPoolSize;
        MaxPoolSize = Math.Max(1, builder.MaxPoolSize);
        ConnectionTimeout = builder.ConnectionTimeout;
        ConnectionLifetime = builder.ConnectionLifetime;
        ConnectionIdleTimeout = builder.ConnectionIdleTimeout;
        StatementCacheSize = builder.StatementCacheSize;
        ValidateConnection = builder.ValidateConnection;
        AuthMode = builder.DbaPrivilege.Trim().ToUpperInvariant() switch
        {
            "SYSDBA" => TnsConst.AuthModeSysDba,
            "SYSOPER" => TnsConst.AuthModeSysOper,
            _ => 0,
        };
    }

    public string ConnectionString { get; }
    public string ConnectionStringWithoutPassword { get; }
    public string PublicConnectionString { get; }
    public string DataSource { get; }
    public string TnsAdmin { get; }
    public string UserId { get; }
    public string Password { get; }
    public bool Pooling { get; }
    public int MinPoolSize { get; }
    public int MaxPoolSize { get; }
    public int ConnectionTimeout { get; }
    public int ConnectionLifetime { get; }
    public int ConnectionIdleTimeout { get; }
    public int StatementCacheSize { get; }
    public bool ValidateConnection { get; }
    public uint AuthMode { get; }

    /// <summary>The time allowed to open a connection or to get one from the pool.</summary>
    public TimeSpan OpenTimeout => TimeSpan.FromSeconds(ConnectionTimeout <= 0 ? 15 : ConnectionTimeout);
}

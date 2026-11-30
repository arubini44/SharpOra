using System.Security.Cryptography;

namespace SharpOra.IntegrationTests;

/// <summary>
/// Integration test targets. Each target is an environment variable holding a
/// connection string (e.g. "Data Source=host:1521/svc;User Id=...;Password=...");
/// tests for a target whose variable is not set are skipped. Never point these
/// variables at a production database: tests create (and drop) their own
/// objects, all named with the SHO_ prefix.
/// </summary>
public static class TestDb
{
    /// <summary>Oracle Database 12.1 (11G verifier).</summary>
    public const string Primary = "SHARPORA_TEST_CONNECTION";

    /// <summary>Oracle Database Free (gvenzl/oracle-free, 12C verifier).</summary>
    public const string Free = "SHARPORA_TEST_CONNECTION_FREE";

    public static TheoryData<string> Targets => new() { Primary, Free };

    public static string ConnectionString(string target)
    {
        var cs = Environment.GetEnvironmentVariable(target);
        Assert.SkipWhen(string.IsNullOrWhiteSpace(cs), $"Environment variable {target} is not set.");
        return cs!;
    }

    public static SharpOraConnection Open(string target, string? extra = null)
    {
        var conn = new SharpOraConnection(ConnectionString(target) + (extra is null ? "" : ";" + extra));
        conn.Open();
        return conn;
    }

    public static async Task<SharpOraConnection> OpenAsync(string target, string? extra = null)
    {
        var conn = new SharpOraConnection(ConnectionString(target) + (extra is null ? "" : ";" + extra));
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        return conn;
    }

    /// <summary>A unique object name with the SHO_ prefix (fits in 30 characters for 12.1).</summary>
    public static string UniqueName(string kind) =>
        $"SHO_{kind}_{Convert.ToHexString(RandomNumberGenerator.GetBytes(4))}".ToUpperInvariant();

    public static int Execute(this SharpOraConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.Add(name, value);
        return cmd.ExecuteNonQuery();
    }

    public static object? Scalar(this SharpOraConnection conn, string sql, params (string Name, object? Value)[] parameters)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
            cmd.Parameters.Add(name, value);
        return cmd.ExecuteScalar();
    }
}

/// <summary>Creates test objects and drops them on dispose.</summary>
public sealed class TempSchema : IDisposable
{
    private readonly SharpOraConnection _connection;
    private readonly List<string> _drops = [];

    public TempSchema(SharpOraConnection connection)
    {
        _connection = connection;
    }

    public string CreateTable(string columns)
    {
        var name = TestDb.UniqueName("T");
        _connection.Execute($"create table {name} ({columns})");
        _drops.Add($"drop table {name} purge");
        return name;
    }

    public string Create(string kind, Func<string, string> ddl)
    {
        var name = TestDb.UniqueName(kind[..1]);
        _connection.Execute(ddl(name));
        _drops.Add($"drop {kind} {name}");
        return name;
    }

    public void Dispose()
    {
        foreach (var drop in Enumerable.Reverse(_drops))
        {
            try
            {
                if (_connection.State == System.Data.ConnectionState.Open)
                    _connection.Execute(drop);
            }
            catch (SharpOraException)
            {
                // best effort
            }
        }
    }
}

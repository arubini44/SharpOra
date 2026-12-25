using SharpOra.FakeServer;

namespace SharpOra.Tests;

/// <summary>Base of the tests that run the whole driver against the in-process fake server.</summary>
public abstract class FakeServerTest : IDisposable
{
    protected FakeOracleServer Server { get; } = new();

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    protected SharpOraConnection Open(string extra = "Pooling=false") => Open(Server, extra);

    protected static SharpOraConnection Open(FakeOracleServer server, string extra = "Pooling=false")
    {
        var conn = new SharpOraConnection(server.ConnectionString + ";" + extra);
        conn.Open();
        return conn;
    }

    /// <summary>Asserts that the connection still works and is in step with the server.</summary>
    protected static void AssertUsable(SharpOraConnection conn, FakeOracleServer server)
    {
        server.Query("select 42 from dual", FakeQuery.Create([new("N", FakeType.Number)], [Wire.Number(42)]));
        using var cmd = new SharpOraCommand("select 42 from dual", conn);
        Assert.Equal(42m, cmd.ExecuteScalar());
    }

    protected void AssertUsable(SharpOraConnection conn) => AssertUsable(conn, Server);

    public virtual void Dispose()
    {
        Server.Dispose();
        Assert.Empty(Server.Errors);
        GC.SuppressFinalize(this);
    }
}

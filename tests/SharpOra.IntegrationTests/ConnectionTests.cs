using System.Data;

namespace SharpOra.IntegrationTests;

public class ConnectionTests
{
    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Open_close_and_version(string target)
    {
        using var conn = new SharpOraConnection(TestDb.ConnectionString(target) + ";Pooling=false");
        Assert.Equal(ConnectionState.Closed, conn.State);
        conn.Open();
        Assert.Equal(ConnectionState.Open, conn.State);
        Assert.Matches(@"^\d+\.\d+\.\d+\.\d+\.\d+$", conn.ServerVersion);
        Assert.True(conn.Ping());
        Assert.True(conn.SessionId > 0);
        var banner = (string)conn.Scalar("select banner from v$version where rownum = 1")!;
        Assert.Contains("Oracle", banner);
        conn.Close();
        Assert.Equal(ConnectionState.Closed, conn.State);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public async Task Open_async(string target)
    {
        await using var conn = new SharpOraConnection(TestDb.ConnectionString(target) + ";Pooling=false");
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        Assert.True(await conn.PingAsync(TestContext.Current.CancellationToken));
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select user from dual";
        var user = (string)(await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
        Assert.Equal(new SharpOraConnectionStringBuilder(TestDb.ConnectionString(target)).UserId.ToUpperInvariant(), user);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Wrong_password_gives_ora_01017(string target)
    {
        var b = new SharpOraConnectionStringBuilder(TestDb.ConnectionString(target)) { Password = "certainly-not-the-password", Pooling = false };
        using var conn = new SharpOraConnection(b.ConnectionString);
        var e = Assert.Throws<SharpOraException>(conn.Open);
        Assert.Equal(1017, e.Number);
        Assert.DoesNotContain("certainly-not-the-password", e.ToString());
        Assert.Equal(ConnectionState.Closed, conn.State);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Unknown_service_gives_ora_12514(string target)
    {
        var b = new SharpOraConnectionStringBuilder(TestDb.ConnectionString(target)) { Pooling = false };
        var ds = b.DataSource;
        int slash = ds.LastIndexOf('/');
        Assert.SkipWhen(slash < 0 || ds.StartsWith('('), "Data Source is not an EZConnect string.");
        b.DataSource = ds[..slash] + "/SHO_NO_SUCH_SERVICE";
        using var conn = new SharpOraConnection(b.ConnectionString);
        var e = Assert.Throws<SharpOraException>(conn.Open);
        Assert.Equal(12514, e.Number);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Connect_descriptor_data_source(string target)
    {
        var b = new SharpOraConnectionStringBuilder(TestDb.ConnectionString(target)) { Pooling = false };
        var d = SharpOraTestAccess.ParseEz(b.DataSource);
        Assert.SkipWhen(d is null, "Data Source is not an EZConnect string.");
        b.DataSource = $"(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST={d!.Value.Host})(PORT={d.Value.Port}))(CONNECT_DATA=(SERVICE_NAME={d.Value.Service})))";
        using var conn = new SharpOraConnection(b.ConnectionString);
        conn.Open();
        Assert.Equal(1m, conn.Scalar("select 1 from dual"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Password_is_removed_from_connection_string_after_open(string target)
    {
        using var conn = new SharpOraConnection(TestDb.ConnectionString(target));
        conn.Open();
        Assert.False(new SharpOraConnectionStringBuilder(conn.ConnectionString).ContainsKey("Password"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Pooling_reuses_sessions(string target)
    {
        var cs = TestDb.ConnectionString(target) + ";Max Pool Size=3";
        int sid1;
        using (var c1 = new SharpOraConnection(cs))
        {
            c1.Open();
            sid1 = c1.SessionId;
        }
        using (var c2 = new SharpOraConnection(cs))
        {
            c2.Open();
            Assert.Equal(sid1, c2.SessionId);
        }
        using var c3 = new SharpOraConnection(cs);
        SharpOraConnection.ClearPool(c3);
        c3.Open();
        Assert.True(c3.Ping());
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Pool_max_size_is_enforced(string target)
    {
        var cs = TestDb.ConnectionString(target) + ";Max Pool Size=1;Connection Timeout=1";
        using var c1 = new SharpOraConnection(cs);
        c1.Open();
        using var c2 = new SharpOraConnection(cs);
        var e = Assert.Throws<SharpOraException>(c2.Open);
        Assert.Contains("pool", e.Message, StringComparison.OrdinalIgnoreCase);
        c1.Close();
        c2.Open();
        Assert.True(c2.Ping());
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Uncommitted_work_is_rolled_back_when_returned_to_pool(string target)
    {
        var cs = TestDb.ConnectionString(target);
        using var admin = TestDb.Open(target, "Pooling=false");
        using var schema = new TempSchema(admin);
        var table = schema.CreateTable("id number");
        using (var conn = new SharpOraConnection(cs))
        {
            conn.Open();
            var tx = conn.BeginTransaction();
            conn.Execute($"insert into {table} values (1)");
            _ = tx; // never committed
        }
        Assert.Equal(0m, admin.Scalar($"select count(*) from {table}"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public async Task Data_source_creates_pooled_connections(string target)
    {
        await using var dataSource = new SharpOraDataSource(TestDb.ConnectionString(target));
        await using var conn = await dataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        Assert.Equal(ConnectionState.Open, conn.State);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select 42 from dual";
        Assert.Equal(42m, await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Factory_creates_working_objects(string target)
    {
        var factory = SharpOraFactory.Instance;
        using var conn = factory.CreateConnection()!;
        conn.ConnectionString = TestDb.ConnectionString(target);
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select :v from dual";
        var p = cmd.CreateParameter();
        p.ParameterName = "v";
        p.Value = "abc";
        cmd.Parameters.Add(p);
        Assert.Equal("abc", cmd.ExecuteScalar());
    }
}

internal static class SharpOraTestAccess
{
    public static (string Host, int Port, string Service)? ParseEz(string dataSource)
    {
        if (dataSource.StartsWith('('))
            return null;
        var text = dataSource.StartsWith("//", StringComparison.Ordinal) ? dataSource[2..] : dataSource;
        int slash = text.IndexOf('/');
        if (slash < 0)
            return null;
        var hostPort = text[..slash];
        var service = text[(slash + 1)..];
        int colon = hostPort.LastIndexOf(':');
        return colon < 0
            ? (hostPort, 1521, service)
            : (hostPort[..colon], int.Parse(hostPort[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture), service);
    }
}

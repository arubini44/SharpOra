using System.Data;
using SharpOra.FakeServer;
using SharpOra.Internal;

namespace SharpOra.Tests;

/// <summary>Errors detected by the driver must not leave the connection out of step with the server.</summary>
public class RobustnessTests : FakeServerTest
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Truncated_output_parameter_keeps_the_connection_in_step(bool async)
    {
        // the response continues for several packets after the truncated value
        Server.Statement("begin :p := rpad('x', 100); end;", _ => new FakeResult { Out = [(0, Wire.Text("xxxxx"), 100)], Padding = 30_000 });
        using var conn = Open();
        using var cmd = new SharpOraCommand("begin :p := rpad('x', 100); end;", conn);
        cmd.Parameters.Add("p", SharpOraDbType.Varchar2, null, ParameterDirection.Output).Size = 5;
        var e = async
            ? await Assert.ThrowsAsync<SharpOraException>(() => cmd.ExecuteNonQueryAsync(Token))
            : Assert.Throws<SharpOraException>(() => cmd.ExecuteNonQuery());
        Assert.Equal(1406, e.Number);
        AssertUsable(conn);
        AssertUsable(conn);
    }

    [Fact]
    public void Unsupported_column_types_do_not_break_the_connection()
    {
        Server.Query("select id, obj, name from t", FakeQuery.Create(
            [new("ID", FakeType.Number), new("OBJ", FakeType.Object), new("NAME", FakeType.Varchar)],
            [Wire.Number(1), new byte[] { 1, 2, 3 }, Wire.Text("one")],
            [Wire.Number(2), null, Wire.Text("two")]));
        using var conn = Open();
        using (var cmd = new SharpOraCommand("select id, obj, name from t", conn))
        {
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            Assert.Equal(1, reader.GetInt32(0));
            Assert.Equal("one", reader.GetString(2));
            Assert.False(reader.IsDBNull(1));
            var e = Assert.Throws<NotSupportedException>(() => reader.GetValue(1));
            Assert.Contains("OBJECT", e.Message, StringComparison.Ordinal);
            Assert.True(reader.Read());
            Assert.True(reader.IsDBNull(1));
            Assert.Equal("two", reader.GetString(2));
            Assert.False(reader.Read());
        }
        AssertUsable(conn);
    }

    [Fact]
    public void Json_columns_are_rejected_without_breaking_the_connection()
    {
        Server.Query("select doc from t", FakeQuery.Create([new("DOC", FakeType.Json)], [new byte[] { 1 }]));
        using var conn = Open();
        using (var cmd = new SharpOraCommand("select doc from t", conn))
        {
            var e = Assert.Throws<SharpOraException>(() => cmd.ExecuteReader());
            Assert.Contains("JSON", e.Message, StringComparison.Ordinal);
        }
        AssertUsable(conn);
    }

    [Fact]
    public void Stored_procedure_parameters_may_have_no_name()
    {
        string? sql = null;
        Server.Statement("BEGIN :1 := f(:2, B => :B); END;", e =>
        {
            sql = e.Sql;
            return new FakeResult { Out = [(0, Wire.Number(7), 0)] };
        });
        using var conn = Open();
        for (int i = 0; i < 2; i++)
        {
            using var cmd = new SharpOraCommand("f", conn) { CommandType = CommandType.StoredProcedure };
            cmd.Parameters.Add(new SharpOraParameter { Value = 1 });
            cmd.Parameters.Add("b", 2);
            var result = cmd.Parameters.Add(new SharpOraParameter { Direction = ParameterDirection.ReturnValue, SharpOraDbType = SharpOraDbType.Int32 });
            cmd.ExecuteNonQuery();
            Assert.Equal(7, result.Value);
        }
        Assert.NotNull(sql);
        Assert.Equal(["execute", "reexecute"], Server.Log); // same text, same cursor
    }

    [Theory]
    [InlineData("a\" => 1); execute immediate 'x'; p(\"b")]
    [InlineData("\"a\"b\"")]
    public void Parameter_names_cannot_add_code_to_a_stored_procedure_call(string name)
    {
        using var cmd = new SharpOraCommand("p") { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add(name, 1);
        Assert.Throws<ArgumentException>(() => cmd.BuildSql());
        cmd.BindByName = false; // the name is not used at all
        Assert.Equal("BEGIN p(:1); END;", cmd.BuildSql());
    }

    [Fact]
    public void The_version_sent_to_the_server_is_the_one_of_the_assembly()
    {
        var version = typeof(SharpOraConnection).Assembly.GetName().Version!;
        Assert.Equal($"{version.Major}.{version.Minor}.{version.Build}", OracleSession.DriverVersion);
        Assert.Equal(OracleSession.EncodeVersion(version), OracleSession.DriverVersionNumber);
        Assert.Equal(0x01203000u, OracleSession.EncodeVersion(new Version(1, 2, 3)));
    }

    [Fact]
    public void Local_time_zone_binds_use_the_offset_of_the_session()
    {
        // the session offset is fixed at logon, the offset of the local time
        // zone changes with the date (daylight saving time)
        byte[]? sent = null;
        Server.Statement("insert into t values (:d)", e =>
        {
            sent = (byte[]?)e.Rows[0][0];
            return new FakeResult { RowCount = 1 };
        });
        var previous = Environment.GetEnvironmentVariable("ORA_SDTZ");
        SharpOraConnection conn;
        try
        {
            Environment.SetEnvironmentVariable("ORA_SDTZ", "+05:00");
            conn = Open();
        }
        finally
        {
            Environment.SetEnvironmentVariable("ORA_SDTZ", previous);
        }
        using (conn)
        {
            using var cmd = new SharpOraCommand("insert into t values (:d)", conn);
            cmd.Parameters.Add("d", SharpOraDbType.TimeStampLTZ, new DateTimeOffset(2024, 7, 1, 12, 0, 0, TimeSpan.Zero), ParameterDirection.Input);
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(Wire.Date(new DateTime(2024, 7, 1, 17, 0, 0)), sent![..7]);
    }
}

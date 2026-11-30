using System.Data;
using System.Diagnostics;

namespace SharpOra.IntegrationTests;

public class PlsqlTests
{
    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Anonymous_block_out_and_in_out(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            begin
              :n_out := :n_in * 2;
              :s := :s || '!';
              :d := :d + 1;
              :ts := systimestamp;
              :nothing := null;
            end;
            """;
        cmd.Parameters.Add("n_in", 21);
        cmd.Parameters.Add(new SharpOraParameter("n_out", SharpOraDbType.Int32) { Direction = ParameterDirection.Output });
        cmd.Parameters.Add(new SharpOraParameter("s", SharpOraDbType.Varchar2, "hi", ParameterDirection.InputOutput) { Size = 10 });
        cmd.Parameters.Add(new SharpOraParameter("d", SharpOraDbType.Date, new DateTime(2024, 12, 31), ParameterDirection.InputOutput));
        cmd.Parameters.Add(new SharpOraParameter("ts", SharpOraDbType.TimeStampTZ) { Direction = ParameterDirection.Output });
        cmd.Parameters.Add(new SharpOraParameter("nothing", SharpOraDbType.Varchar2) { Direction = ParameterDirection.Output });
        Assert.Equal(-1, cmd.ExecuteNonQuery());
        Assert.Equal(42, cmd.Parameters["n_out"].Value);
        Assert.Equal("hi!", cmd.Parameters["s"].Value);
        Assert.Equal(new DateTime(2025, 1, 1), cmd.Parameters["d"].Value);
        Assert.IsType<DateTimeOffset>(cmd.Parameters["ts"].Value);
        Assert.Equal(DBNull.Value, cmd.Parameters["nothing"].Value);

        // execute again with the cached cursor (re-execute path)
        cmd.Parameters["n_in"].Value = 5;
        cmd.Parameters["s"].Value = "x";
        cmd.ExecuteNonQuery();
        Assert.Equal(10, cmd.Parameters["n_out"].Value);
        Assert.Equal("x!", cmd.Parameters["s"].Value);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Output_too_small_reports_error(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "begin :s := rpad('x', 100, 'x'); end;";
        cmd.Parameters.Add(new SharpOraParameter("s", SharpOraDbType.Varchar2) { Direction = ParameterDirection.Output, Size = 10 });
        var e = Assert.Throws<SharpOraException>(() => cmd.ExecuteNonQuery());
        Assert.Equal(6502, e.Number); // PL/SQL: numeric or value error
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Stored_procedure_and_function(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var proc = schema.Create("procedure", name => $"""
            create procedure {name}(p_a in number, p_b in out varchar2, p_c out date) as
            begin
              p_b := p_b || to_char(p_a);
              p_c := date '2000-01-01' + p_a;
            end;
            """);
        var func = schema.Create("function", name => $"""
            create function {name}(p_x in varchar2) return varchar2 as
            begin
              return upper(p_x);
            end;
            """);

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.CommandText = proc;
            cmd.Parameters.Add("p_a", 7);
            cmd.Parameters.Add(new SharpOraParameter("p_b", SharpOraDbType.Varchar2, "v", ParameterDirection.InputOutput) { Size = 50 });
            cmd.Parameters.Add(new SharpOraParameter("p_c", SharpOraDbType.Date) { Direction = ParameterDirection.Output });
            cmd.ExecuteNonQuery();
            Assert.Equal("v7", cmd.Parameters["p_b"].Value);
            Assert.Equal(new DateTime(2000, 1, 8), cmd.Parameters["p_c"].Value);
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.CommandText = func;
            cmd.Parameters.Add(new SharpOraParameter("ret", SharpOraDbType.Varchar2) { Direction = ParameterDirection.ReturnValue, Size = 100 });
            cmd.Parameters.Add("p_x", "abc");
            cmd.ExecuteNonQuery();
            Assert.Equal("ABC", cmd.Parameters["ret"].Value);
        }

        // anonymous block calling the procedure, like legacy code does
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"begin {proc}(:a, :b, :c); end;";
            cmd.Parameters.Add("a", 1);
            cmd.Parameters.Add(new SharpOraParameter("b", SharpOraDbType.Varchar2, "z", ParameterDirection.InputOutput) { Size = 50 });
            cmd.Parameters.Add(new SharpOraParameter("c", SharpOraDbType.Date) { Direction = ParameterDirection.Output });
            cmd.ExecuteNonQuery();
            Assert.Equal("z1", cmd.Parameters["b"].Value);
        }

        // by position: names are irrelevant, the return value may be anywhere
        using (var cmd = conn.CreateCommand())
        {
            cmd.BindByName = false;
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.CommandText = proc;
            cmd.Parameters.Add("x", 3);
            cmd.Parameters.Add(new SharpOraParameter("x", SharpOraDbType.Varchar2, "w", ParameterDirection.InputOutput) { Size = 50 });
            cmd.Parameters.Add(new SharpOraParameter { SharpOraDbType = SharpOraDbType.Date, Direction = ParameterDirection.Output });
            cmd.ExecuteNonQuery();
            Assert.Equal("w3", cmd.Parameters[1].Value);
            Assert.Equal(new DateTime(2000, 1, 4), cmd.Parameters[2].Value);
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.BindByName = false;
            cmd.CommandType = CommandType.StoredProcedure;
            cmd.CommandText = func;
            cmd.Parameters.Add("arg", "def");
            cmd.Parameters.Add(new SharpOraParameter("ret", SharpOraDbType.Varchar2) { Direction = ParameterDirection.ReturnValue, Size = 100 });
            cmd.ExecuteNonQuery();
            Assert.Equal("DEF", cmd.Parameters["ret"].Value);
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.BindByName = false;
            cmd.CommandText = $"begin {proc}(:1, :2, :3); end;";
            cmd.Parameters.Add("c", 2);
            cmd.Parameters.Add(new SharpOraParameter("b", SharpOraDbType.Varchar2, "q", ParameterDirection.InputOutput) { Size = 50 });
            cmd.Parameters.Add(new SharpOraParameter("a", SharpOraDbType.Date) { Direction = ParameterDirection.Output });
            cmd.ExecuteNonQuery();
            Assert.Equal("q2", cmd.Parameters["b"].Value);
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Ref_cursor_out_parameters(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number, name varchar2(20), doc clob");
        for (int i = 1; i <= 250; i++)
            conn.Execute($"insert into {table} values (:i, :n, :d)", ("i", i), ("n", "n" + i), ("d", i % 50 == 0 ? new string('d', 40000) : "doc" + i));

        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"begin open :c1 for select id, name from {table} order by id; open :c2 for select id, doc from {table} where mod(id, 50) = 0 order by id; end;";
        cmd.Parameters.Add(new SharpOraParameter("c1", SharpOraDbType.RefCursor) { Direction = ParameterDirection.Output });
        cmd.Parameters.Add(new SharpOraParameter("c2", SharpOraDbType.RefCursor) { Direction = ParameterDirection.Output });
        cmd.ExecuteNonQuery();

        using var r1 = (SharpOraDataReader)cmd.Parameters["c1"].Value!;
        int count = 0;
        while (r1.Read())
        {
            count++;
            Assert.Equal(count, r1.GetInt32(0));
            Assert.Equal("n" + count, r1.GetString(1));
        }
        Assert.Equal(250, count);

        using var r2 = (SharpOraDataReader)cmd.Parameters["c2"].Value!;
        Assert.Equal("CLOB", r2.GetDataTypeName(1));
        int docs = 0;
        while (r2.Read())
        {
            docs++;
            Assert.Equal(40000, r2.GetString(1).Length);
        }
        Assert.Equal(5, docs);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Errors_carry_the_ora_code(string target)
    {
        using var conn = TestDb.Open(target);
        var e = Assert.Throws<SharpOraException>(() => conn.Scalar("select * from sho_table_that_does_not_exist"));
        Assert.Equal(942, e.Number);
        Assert.StartsWith("ORA-00942", e.Message);
        Assert.Equal(14, e.Offset);

        e = Assert.Throws<SharpOraException>(() => conn.Execute("begin raise_application_error(-20123, 'custom failure'); end;"));
        Assert.Equal(20123, e.Number);
        Assert.Contains("custom failure", e.Message);

        e = Assert.Throws<SharpOraException>(() => conn.Execute("declare x number; begin select 1 into x from dual where 1 = 0; end;"));
        Assert.Equal(1403, e.Number);

        e = Assert.Throws<SharpOraException>(() => conn.Scalar("select 1/0 from dual"));
        Assert.Equal(1476, e.Number);

        e = Assert.Throws<SharpOraException>(() => conn.Scalar("select to_number('x') from dual"));
        Assert.Equal(1722, e.Number);

        // the connection keeps working after errors
        Assert.Equal(1m, conn.Scalar("select 1 from dual"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Error_while_fetching_rows(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select 1 / (300 - level) from dual connect by level <= 1000";
        cmd.FetchSize = 50;
        using var r = cmd.ExecuteReader();
        int rows = 0;
        var e = Assert.Throws<SharpOraException>(() =>
        {
            while (r.Read())
                rows++;
        });
        Assert.Equal(1476, e.Number);
        Assert.True(rows >= 250);
        r.Close();
        Assert.Equal(1m, conn.Scalar("select 1 from dual"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Unique_constraint_violation(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number primary key");
        conn.Execute($"insert into {table} values (1)");
        var e = Assert.Throws<SharpOraException>(() => conn.Execute($"insert into {table} values (:i)", ("i", 1)));
        Assert.Equal(1, e.Number);
        conn.Execute($"insert into {table} values (:i)", ("i", 2));
        Assert.Equal(2m, conn.Scalar($"select count(*) from {table}"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Compilation_error_is_reported(string target)
    {
        using var conn = TestDb.Open(target);
        var e = Assert.Throws<SharpOraException>(() => conn.Execute("begin this is not valid; end;"));
        Assert.Equal(6550, e.Number);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Command_timeout_interrupts_the_call(string target)
    {
        using var conn = TestDb.Open(target, "Pooling=false");
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "begin dbms_lock.sleep(10); end;";
        cmd.CommandTimeout = 1;
        var sw = Stopwatch.StartNew();
        var e = Assert.Throws<SharpOraException>(() => cmd.ExecuteNonQuery());
        Assert.Equal(1013, e.Number);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), sw.Elapsed.ToString());
        Assert.Equal(1m, conn.Scalar("select 1 from dual"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public async Task Cancellation_token_interrupts_the_call(string target)
    {
        await using var conn = await TestDb.OpenAsync(target, "Pooling=false");
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "begin dbms_lock.sleep(10); end;";
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cmd.ExecuteNonQueryAsync(cts.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(8), sw.Elapsed.ToString());
        cmd.CommandText = "select 2 from dual";
        Assert.Equal(2m, await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Killed_session_is_detected(string target)
    {
        using var victim = TestDb.Open(target, "Pooling=false");
        using var killer = TestDb.Open(target, "Pooling=false");
        int sid = victim.SessionId;
        var serial = killer.Scalar("select serial# from v$session where sid = :s", ("s", sid));
        try
        {
            killer.Execute($"alter system kill session '{sid},{serial}' immediate");
        }
        catch (SharpOraException e) when (e.Number == 1031)
        {
            Assert.Skip("No privilege to kill sessions.");
        }
        var ex = Assert.ThrowsAny<SharpOraException>(() => victim.Scalar("select 1 from dual"));
        Assert.True(ex.IsSessionDead, $"{ex.Number}: {ex.Message}");
    }
}

public class LobTests
{
    public static TheoryData<string, int> Sizes()
    {
        var data = new TheoryData<string, int>();
        foreach (var target in new[] { TestDb.Primary, TestDb.Free })
        {
            foreach (var size in new[] { 0, 1, 4000, 4001, 32767, 32768, 65537, 1024 * 1024 + 3 })
                data.Add(target, size);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Sizes))]
    public void Clob_and_blob_round_trip(string target, int size)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number, c clob, b blob, nc nclob");
        var text = string.Concat(Enumerable.Range(0, size).Select(i => (char)('A' + i % 26)));
        var ntext = string.Concat(Enumerable.Range(0, size).Select(i => i % 10 == 0 ? '€' : (char)('a' + i % 26)));
        var bytes = Enumerable.Range(0, size).Select(i => (byte)(i * 7)).ToArray();

        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"insert into {table} values (1, :c, :b, :nc)";
            cmd.Parameters.Add(new SharpOraParameter("c", SharpOraDbType.Clob) { Value = text });
            cmd.Parameters.Add(new SharpOraParameter("b", SharpOraDbType.Blob) { Value = bytes });
            cmd.Parameters.Add(new SharpOraParameter("nc", SharpOraDbType.NClob) { Value = ntext });
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"select c, b, nc, dbms_lob.getlength(c), dbms_lob.getlength(b), dbms_lob.getlength(nc) from {table}";
            using var r = cmd.ExecuteReader();
            Assert.True(r.Read());
            if (size == 0)
            {
                Assert.True(r.IsDBNull(0) || r.GetString(0).Length == 0);
                return;
            }
            Assert.Equal(size, r.GetInt32(3));
            Assert.Equal(size, r.GetInt32(4));
            Assert.Equal(size, r.GetInt32(5));
            Assert.Equal(text, r.GetString(0));
            Assert.Equal(bytes, (byte[])r.GetValue(1));
            Assert.Equal(ntext, r.GetString(2));
            using var stream = r.GetStream(1);
            Assert.Equal(size, stream.Length);
            Assert.Equal(text, r.GetTextReader(0).ReadToEnd());
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Plsql_lob_parameters(string target)
    {
        using var conn = TestDb.Open(target);
        var big = new string('q', 100_000);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            declare
              l_len number;
            begin
              l_len := dbms_lob.getlength(:c_in);
              :len := l_len;
              :c_out := :c_in || 'END';
              :b_out := utl_raw.cast_to_raw('raw data');
              :s_long := rpad('s', 30000, 's');
            end;
            """;
        cmd.Parameters.Add(new SharpOraParameter("c_in", SharpOraDbType.Clob) { Value = big });
        cmd.Parameters.Add(new SharpOraParameter("len", SharpOraDbType.Int64) { Direction = ParameterDirection.Output });
        cmd.Parameters.Add(new SharpOraParameter("c_out", SharpOraDbType.Clob) { Direction = ParameterDirection.Output });
        cmd.Parameters.Add(new SharpOraParameter("b_out", SharpOraDbType.Blob) { Direction = ParameterDirection.Output });
        cmd.Parameters.Add(new SharpOraParameter("s_long", SharpOraDbType.Clob) { Direction = ParameterDirection.Output });
        cmd.ExecuteNonQuery();
        Assert.Equal(100_000L, cmd.Parameters["len"].Value);
        Assert.Equal(big + "END", cmd.Parameters["c_out"].Value);
        Assert.Equal("raw data"u8.ToArray(), cmd.Parameters["b_out"].Value);
        Assert.Equal(30000, ((string)cmd.Parameters["s_long"].Value!).Length);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Long_varchar_in_plsql_becomes_clob(string target)
    {
        using var conn = TestDb.Open(target);
        var big = new string('w', 50_000);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "begin :n := dbms_lob.getlength(:v); end;";
        cmd.Parameters.Add("v", big);
        cmd.Parameters.Add(new SharpOraParameter("n", SharpOraDbType.Int32) { Direction = ParameterDirection.Output });
        cmd.ExecuteNonQuery();
        Assert.Equal(50_000, cmd.Parameters["n"].Value);
    }
}

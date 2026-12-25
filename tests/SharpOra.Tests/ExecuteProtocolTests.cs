using System.Data;
using System.Data.Common;
using System.Text;
using SharpOra.FakeServer;

namespace SharpOra.Tests;

/// <summary>DML, array binding, returned cursors and transactions through the whole driver.</summary>
public class ExecuteProtocolTests : FakeServerTest
{
    private const string Insert = "insert into t (id, name, created) values (:id, :name, :created)";

    // ------------------------------------------------------------------
    // array binding
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(false, 3)]
    [InlineData(true, 3)]
    [InlineData(false, 5000)]   // a request of many packets
    public async Task Array_binding_sends_all_rows_in_one_request(bool async, int count)
    {
        IReadOnlyList<object?[]>? rows = null;
        IReadOnlyList<FakeBind>? binds = null;
        Server.Statement(Insert, e =>
        {
            (rows, binds) = (e.Rows, e.Binds);
            Assert.True(e.Commit);
            return new FakeResult { RowCount = e.Iterations };
        });
        var ids = Enumerable.Range(0, count).ToArray();
        var names = ids.Select(i => i % 3 == 1 ? null : new string('\u00e8', i % 40 + 1)).ToArray();
        var dates = ids.Select(i => new DateTime(2024, 1, 1).AddSeconds(i)).ToArray();
        using var conn = Open();
        using var cmd = new SharpOraCommand(Insert, conn) { ArrayBindCount = count };
        cmd.Parameters.Add("id", ids);
        cmd.Parameters.Add("name", names);
        cmd.Parameters.Add("created", dates);
        for (int pass = 0; pass < 2; pass++)
        {
            Assert.Equal(count, async ? await cmd.ExecuteNonQueryAsync(Token) : cmd.ExecuteNonQuery());
            Assert.Equal(count, rows!.Count);
            for (int i = 0; i < count; i++)
            {
                Assert.Equal(Wire.Number(i), rows[i][0]);
                Assert.Equal(names[i] is { } name ? Wire.Text(name) : null, rows[i][1]);
                Assert.Equal(Wire.Date(dates[i]), rows[i][2]);
            }
        }
        Assert.True(binds![1].BufferSize >= names.Max(n => Encoding.UTF8.GetByteCount(n ?? "")));
        Assert.Equal([$"execute x{count}", $"reexecute x{count}"], Server.Log);
        AssertUsable(conn);
    }

    [Fact]
    public void Array_binding_handles_nulls_lobs_and_long_values()
    {
        IReadOnlyList<object?[]> rows = [];
        Server.Statement("insert into t values (:c, :s, :n)", e =>
        {
            rows = e.Rows;
            return new FakeResult { RowCount = e.Iterations };
        });
        using var conn = Open();
        using var cmd = new SharpOraCommand("insert into t values (:c, :s, :n)", conn) { ArrayBindCount = 3 };
        cmd.Parameters.Add("c", SharpOraDbType.Clob, new[] { "first", null, new string('y', 50_000) }, ParameterDirection.Input);
        cmd.Parameters.Add("s", new[] { "short", new string('z', 9000), null });     // longer than a VARCHAR2: sent after the others
        cmd.Parameters.Add("n", new object?[] { 1, DBNull.Value, null });
        Assert.Equal(3, cmd.ExecuteNonQuery());
        Assert.Equal("first", ((FakeLob)rows[0][0]!).Text);
        Assert.Null(rows[1][0]);
        Assert.Equal(50_000, ((FakeLob)rows[2][0]!).Text.Length);
        Assert.Equal(Wire.Text("short"), rows[0][1]);
        Assert.Equal(9000, ((byte[])rows[1][1]!).Length);
        Assert.Null(rows[2][1]);
        Assert.Equal(Wire.Number(1), rows[0][2]);
        Assert.Null(rows[1][2]);
        Assert.Null(rows[2][2]);
        AssertUsable(conn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_array_binding_leaves_nothing_behind(bool inTransaction)
    {
        Server.Statement(Insert, _ => new FakeResult { Error = 1, ErrorMessage = "ORA-00001: unique constraint violated", RowCount = 2, TransactionOpen = true });
        using var conn = Open();
        using var tx = inTransaction ? conn.BeginTransaction() : null;
        using var cmd = new SharpOraCommand(Insert, conn) { ArrayBindCount = 4 };
        cmd.Parameters.Add("id", new[] { 1, 2, 2, 3 });
        cmd.Parameters.Add("name", new string[4]);
        cmd.Parameters.Add("created", SharpOraDbType.Date, new DateTime[4], ParameterDirection.Input);
        var e = Assert.Throws<SharpOraException>(() => cmd.ExecuteNonQuery());
        Assert.Equal(1, e.Number);
        Assert.Equal(2, e.Offset); // the index of the failing row
        Assert.Equal(inTransaction ? ["execute x4"] : ["execute x4", "rollback"], Server.Log);
    }

    [Fact]
    public void Array_binding_rejects_what_it_does_not_support()
    {
        Server.Query("select :a from dual", FakeQuery.Create([new("A", FakeType.Number)]));
        using var conn = Open();
        void Fails<T>(string sql, object? value, ParameterDirection direction = ParameterDirection.Input)
            where T : Exception
        {
            using var cmd = new SharpOraCommand(sql, conn) { ArrayBindCount = 2 };
            cmd.Parameters.Add("a", SharpOraDbType.Int32, value, direction);
            Assert.Throws<T>(() => cmd.ExecuteNonQuery());
        }
        Fails<NotSupportedException>("select :a from dual", new[] { 1, 2 });
        Fails<NotSupportedException>("begin p(:a); end;", new[] { 1, 2 });
        Fails<NotSupportedException>("insert into t values (seq.nextval) returning id into :a", new[] { 1, 2 }, ParameterDirection.Output);
        Fails<NotSupportedException>("insert into t values (:a)", new[] { 1, 2 }, ParameterDirection.InputOutput);
        Fails<InvalidOperationException>("insert into t values (:a)", new[] { 1 });         // too short
        Fails<InvalidOperationException>("insert into t values (:a)", 1);                    // not an array
        Fails<InvalidOperationException>("insert into t values (1)", new[] { 1, 2 });       // nothing to bind
        using (var cmd = new SharpOraCommand("insert into t values (:a)", conn))
        {
            cmd.Parameters.Add("a", new[] { 1, 2 }); // an array without ArrayBindCount
            Assert.Contains("ArrayBindCount", Assert.Throws<NotSupportedException>(() => cmd.ExecuteNonQuery()).Message, StringComparison.Ordinal);
        }
        Assert.Empty(Server.Log); // nothing reached the server
        AssertUsable(conn);
    }

    [Fact]
    public void Array_type_covers_all_elements()
    {
        var p = new SharpOraParameter { Value = new[] { new DateTime(2024, 1, 1), new DateTime(2024, 1, 1).AddTicks(1) } };
        Assert.Equal(SharpOraDbType.TimeStamp, p.SharpOraDbType);
        p.Value = new object?[] { null, DBNull.Value, 5L };
        Assert.Equal(SharpOraDbType.Int64, p.SharpOraDbType);
        p.Value = new byte[] { 1, 2 };
        Assert.Equal(SharpOraDbType.Raw, p.SharpOraDbType);
    }

    // ------------------------------------------------------------------
    // single values
    // ------------------------------------------------------------------

    [Fact]
    public void Values_of_different_lengths_share_the_cursor()
    {
        var received = new List<int>();
        Server.Statement("insert into t values (:s, :r)", e =>
        {
            received.Add(((byte[])e.Rows[0][0]!).Length);
            received.Add(((byte[])e.Rows[0][1]!).Length);
            return new FakeResult { RowCount = 1 };
        });
        using var conn = Open();
        int[] lengths = [100, 1, 499, 500, 7, 501, 1000, 1, 1001, 1];
        foreach (int length in lengths)
        {
            using var cmd = new SharpOraCommand("insert into t values (:s, :r)", conn);
            cmd.Parameters.Add("s", new string('s', length));
            cmd.Parameters.Add("r", new byte[Math.Min(length, 128)]);
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(lengths.SelectMany(l => (int[])[l, Math.Min(l, 128)]), received);
        // declared again only for longer values, and to leave the LONG format
        Assert.Equal(["execute", "reexecute", "reexecute", "reexecute", "reexecute", "execute", "reexecute", "reexecute", "execute", "execute"], Server.Log);
        AssertUsable(conn);
    }

    [Fact]
    public void Value_that_cannot_be_encoded_does_not_break_the_connection()
    {
        Server.Statement(Insert, _ => new FakeResult { RowCount = 1 });
        using var conn = Open();
        using (var cmd = new SharpOraCommand(Insert, conn))
        {
            cmd.Parameters.Add("id", SharpOraDbType.Decimal, double.NaN, ParameterDirection.Input);
            cmd.Parameters.Add("name", new string('n', 3000));
            cmd.Parameters.Add("created", DateTime.Today);
            Assert.Throws<ArgumentException>(() => cmd.ExecuteNonQuery());
            Assert.Empty(Server.Log);
            cmd.Parameters["id"].Value = 1;
            Assert.Equal(1, cmd.ExecuteNonQuery());
        }
        AssertUsable(conn);
    }

    // ------------------------------------------------------------------
    // cursors returned by PL/SQL
    // ------------------------------------------------------------------

    private static FakeQuery Numbers(int first, int count) => new()
    {
        Columns = [new($"N{first}", FakeType.Number)],
        RowCount = count,
        Row = i => [Wire.Number(first + i)],
    };

    private static async Task<int> CountAsync(DbDataReader reader, int first, bool async)
    {
        int n = 0;
        while (async ? await reader.ReadAsync(Token) : reader.Read())
            Assert.Equal(first + n++, reader.GetInt32(0));
        return n;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Implicit_results_are_result_sets(bool async)
    {
        Server.Statement("begin p; end;", _ => new FakeResult { ImplicitResults = [Numbers(0, 250), Numbers(1000, 0), Numbers(2000, 3), Numbers(3000, 3)] });
        using var conn = Open("Pooling=false;Statement Cache Size=0");
        using (var cmd = new SharpOraCommand("begin p; end;", conn))
        using (var reader = async ? await cmd.ExecuteReaderAsync(Token) : cmd.ExecuteReader())
        {
            Assert.Equal("N0", reader.GetName(0));
            Assert.Equal(250, await CountAsync(reader, 0, async));
            Assert.Empty(Server.ClosedCursors); // closing the block's cursor would close its results
            Assert.True(async ? await reader.NextResultAsync(Token) : reader.NextResult());
            Assert.Equal("N1000", reader.GetName(0));
            Assert.False(reader.HasRows);
            Assert.Equal(0, await CountAsync(reader, 1000, async));
            Assert.True(reader.NextResult());
            Assert.True(reader.Read()); // left before its end; the last one is never reached
        }
        AssertUsable(conn);
        Assert.Equal(5, Server.ClosedCursors.Distinct().Count()); // all given back and the block's, each one once
        Assert.Equal(5, Server.ClosedCursors.Count);
    }

    /// <summary>Output values, returned cursors and errors, with responses that arrive in small pieces.</summary>
    [Theory]
    [InlineData(512, 100, false, false)]
    [InlineData(512, 100, false, true)]
    [InlineData(512, 100, true, true)]
    [InlineData(512, 0, true, false)]
    [InlineData(8192, 3000, false, true)]
    [InlineData(8192, 3000, true, true)]
    public async Task Output_values_are_read_correctly_however_the_response_is_split(int sdu, int pieceSize, bool endOfResponse, bool async)
    {
        using var server = new FakeOracleServer(fieldVersion: endOfResponse ? 24 : 7, sdu: sdu) { EndOfResponse = endOfResponse };
        var text = string.Concat(Enumerable.Range(0, 5000).Select(i => (char)('\u00e0' + i % 20)));
        server.Statement("begin p(:t, :n, :c, :z); end;", _ => new FakeResult
        {
            Out = [(0, Wire.Text(text), 0), (1, Wire.Number(-12345), 0), (2, Numbers(5, 300), 0), (3, null, 0)],
            ImplicitResults = [Numbers(100, 120), Numbers(200, 1)],
            Padding = 1500,
        });
        server.Statement("begin fail; end;", _ => new FakeResult { Error = 20001, ErrorMessage = "ORA-20001: " + new string('m', 1900) });
        using (var conn = Open(server))
        {
            server.SendPieceSize = pieceSize;
            for (int pass = 0; pass < 2; pass++)
            {
                using var cmd = new SharpOraCommand("begin p(:t, :n, :c, :z); end;", conn);
                var t = cmd.Parameters.Add("t", SharpOraDbType.Varchar2, null, ParameterDirection.Output);
                t.Size = 32767;
                var n = cmd.Parameters.Add("n", SharpOraDbType.Int32, null, ParameterDirection.Output);
                var c = cmd.Parameters.Add("c", SharpOraDbType.RefCursor, null, ParameterDirection.Output);
                var z = cmd.Parameters.Add("z", SharpOraDbType.Varchar2, null, ParameterDirection.Output);
                using var reader = async ? await cmd.ExecuteReaderAsync(Token) : cmd.ExecuteReader();
                Assert.Equal(text, t.Value);
                Assert.Equal(-12345, n.Value);
                Assert.Equal(DBNull.Value, z.Value);
                using (var cursor = (SharpOraDataReader)c.Value!)
                    Assert.Equal(300, await CountAsync(cursor, 5, async));
                Assert.Equal(120, await CountAsync(reader, 100, async));
                Assert.True(reader.NextResult());
                Assert.Equal(1, await CountAsync(reader, 200, async));
            }
            using (var cmd = new SharpOraCommand("begin fail; end;", conn))
            {
                var e = async
                    ? await Assert.ThrowsAsync<SharpOraException>(() => cmd.ExecuteNonQueryAsync(Token))
                    : Assert.Throws<SharpOraException>(() => cmd.ExecuteNonQuery());
                Assert.Equal(20001, e.Number);
                Assert.EndsWith("mmm", e.Message, StringComparison.Ordinal);
            }
            AssertUsable(conn, server);
        }
        Assert.Empty(server.Errors);
    }

    [Fact]
    public void Implicit_results_end_with_false()
    {
        Server.Statement("begin p; end;", _ => new FakeResult { ImplicitResults = [Numbers(0, 2)] });
        using var conn = Open();
        using (var cmd = new SharpOraCommand("begin p; end;", conn))
        using (var reader = cmd.ExecuteReader())
        {
            Assert.False(reader.NextResult());
            Assert.False(reader.NextResult());
            Assert.Equal(0, reader.FieldCount);
            Assert.False(reader.Read());
        }
        AssertUsable(conn);
        Assert.Single(Server.ClosedCursors);
    }

    [Fact]
    public void Ref_cursor_parameters_are_readers()
    {
        Server.Statement("begin open_it(:c, :j); end;", _ => new FakeResult
        {
            Out = [(0, Numbers(0, 250), 0), (1, FakeQuery.Create([new("DOC", FakeType.Json)], [new byte[] { 1 }]), 0)],
        });
        using var conn = Open();
        using (var cmd = new SharpOraCommand("begin open_it(:c, :j); end;", conn))
        {
            var c = cmd.Parameters.Add("c", SharpOraDbType.RefCursor, null, ParameterDirection.Output);
            var j = cmd.Parameters.Add("j", SharpOraDbType.RefCursor, null, ParameterDirection.Output);
            cmd.ExecuteNonQuery();
            using (var json = (SharpOraDataReader)j.Value!)
                Assert.Contains("JSON", Assert.Throws<SharpOraException>(() => json.Read()).Message, StringComparison.Ordinal);
            using var reader = (SharpOraDataReader)c.Value!;
            for (int i = 0; i < 250; i++)
            {
                Assert.True(reader.Read());
                Assert.Equal(i, reader.GetInt32(0));
            }
            Assert.False(reader.Read());
        }
        AssertUsable(conn);
        Assert.Equal(2, Server.ClosedCursors.Count);
    }

    [Theory]
    [InlineData(false, 250)]
    [InlineData(true, 250)]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    public void Returned_cursors_with_lob_columns_give_all_rows(bool fetchOnDefine, int count)
    {
        Server.FetchOnDefine = fetchOnDefine;
        var query = new FakeQuery
        {
            Columns = [new("ID", FakeType.Number), new("BODY", FakeType.Clob)],
            RowCount = count,
            Row = i => [Wire.Number(i), new FakeLob { Type = FakeType.Clob, Text = "text " + i }],
        };
        Server.Statement("begin p(:c); end;", _ => new FakeResult { Out = [(0, query, 0)], ImplicitResults = [query] });
        using var conn = Open();
        using (var cmd = new SharpOraCommand("begin p(:c); end;", conn))
        {
            var c = cmd.Parameters.Add("c", SharpOraDbType.RefCursor, null, ParameterDirection.Output);
            using var implicitResult = cmd.ExecuteReader();
            using var parameter = (SharpOraDataReader)c.Value!;
            foreach (var reader in (SharpOraDataReader[])[parameter, implicitResult])
            {
                int i = 0;
                for (; reader.Read(); i++)
                {
                    Assert.Equal(i, reader.GetInt32(0));
                    Assert.Equal("text " + i, reader.GetString(1));
                }
                Assert.Equal(count, i);
            }
        }
        AssertUsable(conn);
    }

    [Fact]
    public void Nested_cursors_are_read_while_the_outer_one_is_open()
    {
        Server.Query("select id, cursor(...)", new FakeQuery
        {
            Columns = [new("ID", FakeType.Number), new("C", FakeType.Cursor)],
            RowCount = 220,
            Row = i => [Wire.Number(i), Numbers(i * 10, 3)],
        });
        using var conn = Open();
        using (var cmd = new SharpOraCommand("select id, cursor(...)", conn))
        using (var reader = cmd.ExecuteReader())
        {
            int i = 0;
            for (; reader.Read(); i++)
            {
                using var nested = reader.GetDataReader(1);
                for (int k = 0; k < 3; k++)
                {
                    Assert.True(nested.Read());
                    Assert.Equal(i * 10 + k, nested.GetInt32(0));
                }
                Assert.Equal(i, reader.GetInt32(0)); // the outer row is untouched
            }
            Assert.Equal(220, i);
        }
        AssertUsable(conn);
    }

    // ------------------------------------------------------------------
    // transactions
    // ------------------------------------------------------------------

    [Fact]
    public async Task Commit_and_rollback_with_a_cancelled_token()
    {
        Server.Statement(Insert, e => new FakeResult { RowCount = 1, TransactionOpen = !e.Commit });
        using var conn = Open();
        var cancelled = new CancellationToken(canceled: true);
        await using (var tx = conn.BeginTransaction())
        {
            // not sent at all: the transaction can still be committed or rolled back
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tx.CommitAsync(cancelled));
            Assert.Empty(Server.Log);
            await tx.RollbackAsync(cancelled); // undoing always works
        }
        Assert.Equal(["rollback"], Server.Log);
        AssertUsable(conn);
    }
}

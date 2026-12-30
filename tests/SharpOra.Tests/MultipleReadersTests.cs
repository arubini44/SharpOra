using System.Data;
using SharpOra.FakeServer;

namespace SharpOra.Tests;

/// <summary>Several readers open on one connection, and what happens to them when something else is closed.</summary>
public class MultipleReadersTests : FakeServerTest
{
    /// <summary>A query of <paramref name="count"/> rows with the values first, first + 1, ...</summary>
    private static FakeQuery Sequence(int first, int count) => new()
    {
        Columns = [new("N", FakeType.Number)],
        RowCount = count,
        Row = i => [Wire.Number(first + i)],
    };

    private void Numbers(string sql, int first, int count) => Server.Query(sql, Sequence(first, count));

    private static SharpOraDataReader Read(SharpOraConnection conn, string sql, int fetchSize = 10)
    {
        using var cmd = new SharpOraCommand(sql, conn) { FetchSize = fetchSize };
        return cmd.ExecuteReader();
    }

    private static void AssertRow(SharpOraDataReader reader, int expected)
    {
        Assert.True(reader.Read());
        Assert.Equal(expected, reader.GetInt32(0));
    }

    private static void AssertRest(SharpOraDataReader reader, int first, int count)
    {
        for (int i = 0; i < count; i++)
            AssertRow(reader, first + i);
        Assert.False(reader.Read());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Readers_are_read_in_turns(bool async)
    {
        Numbers("select a", 0, 95);
        Numbers("select b", 1000, 95);
        Numbers("select c", 2000, 95);
        using var conn = Open();
        using var a = Read(conn, "select a");
        using var b = Read(conn, "select b", fetchSize: 7); // the batches end at different rows
        using var c = Read(conn, "select c", fetchSize: 1);
        for (int i = 0; i < 95; i++)
        {
            Assert.True(async ? await a.ReadAsync(Token) : a.Read());
            Assert.True(async ? await b.ReadAsync(Token) : b.Read());
            Assert.True(async ? await c.ReadAsync(Token) : c.Read());
            Assert.Equal((i, 1000 + i, 2000 + i), (a.GetInt32(0), b.GetInt32(0), c.GetInt32(0)));
        }
        Assert.False(a.Read());
        Assert.False(b.Read());
        Assert.False(c.Read());
        AssertUsable(conn);
    }

    [Fact]
    public void Other_commands_run_while_a_reader_is_open()
    {
        Numbers("select a", 0, 60);
        Server.Statement("update t set x = 1", _ => new FakeResult { RowCount = 3, TransactionOpen = false });
        Server.Statement("SAVEPOINT s", _ => new FakeResult { TransactionOpen = true });
        using var conn = Open();
        using var reader = Read(conn, "select a");
        AssertRow(reader, 0);
        using (var update = new SharpOraCommand("update t set x = 1", conn))
            Assert.Equal(3, update.ExecuteNonQuery());
        AssertUsable(conn); // a scalar
        Assert.True(conn.Ping());
        for (int i = 1; i < 20; i++)
            AssertRow(reader, i);
        using (var tx = conn.BeginTransaction())
            tx.Commit();
        for (int i = 20; i < 40; i++)
            AssertRow(reader, i);
        using (conn.BeginTransaction())
        {
        }
        AssertRest(reader, 40, 20);
    }

    [Fact]
    public void One_statement_can_be_open_several_times()
    {
        // also with the same command object
        Numbers("select a", 0, 25);
        using var conn = Open();
        using var cmd = new SharpOraCommand("select a", conn) { FetchSize = 10 };
        using var first = cmd.ExecuteReader();
        AssertRow(first, 0);
        using var second = cmd.ExecuteReader();
        AssertRest(second, 0, 25);
        AssertRest(first, 1, 24);
        AssertUsable(conn);
    }

    [Fact]
    public void A_statement_repeated_inside_its_own_reader_is_parsed_once_per_level()
    {
        // walking a tree with one query per node
        Numbers("select children", 0, 3);
        using var conn = Open();
        int nodes = 0;
        void Walk(int depth)
        {
            using var reader = Read(conn, "select children");
            while (reader.Read())
            {
                nodes++;
                if (depth < 2)
                    Walk(depth + 1);
            }
        }
        for (int i = 0; i < 2; i++)
            Walk(0);
        Assert.Equal(2 * (3 + 9 + 27), nodes);
        // 26 executions: without a cursor to use again each of them would parse
        Assert.Equal(26, Server.Log.Count(l => l is "execute" or "reexecute"));
        Assert.InRange(Server.Log.Count(l => l == "execute"), 3, 10);
        AssertUsable(conn);
    }

    [Fact]
    public void A_statement_in_use_survives_its_eviction_from_the_cache()
    {
        Numbers("select a", 0, 50);
        for (int i = 0; i < 5; i++)
            Numbers("select other " + i, i, 1);
        using var conn = Open("Pooling=false;Statement Cache Size=2");
        using (var reader = Read(conn, "select a"))
        {
            AssertRow(reader, 0);
            for (int i = 0; i < 5; i++)
            {
                using var other = Read(conn, "select other " + i);
                AssertRest(other, i, 1);
            }
            AssertRest(reader, 1, 49);
        }
        AssertUsable(conn);
        AssertUsable(conn);
        Assert.Contains(1, Server.ClosedCursors); // the evicted statement, once its reader was closed
    }

    [Fact]
    public void Closing_one_reader_does_not_affect_the_others()
    {
        Numbers("select a", 0, 30);
        Numbers("select b", 100, 30);
        using var conn = Open();
        var a = Read(conn, "select a");
        using var b = Read(conn, "select b");
        AssertRow(a, 0);
        AssertRow(b, 100);
        a.Dispose();
        AssertRest(b, 101, 29);
        AssertUsable(conn);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_the_connection_closes_every_reader(bool async)
    {
        Numbers("select a", 0, 30);
        Numbers("select b", 100, 30);
        Server.Statement("begin open :c; end;", _ => new FakeResult { Out = [(0, Sequence(500, 30), 0)] });
        using var conn = Open("Max Pool Size=1");
        using var a = Read(conn, "select a");
        using var b = Read(conn, "select b");
        using var call = new SharpOraCommand("begin open :c; end;", conn);
        var c = call.Parameters.Add("c", SharpOraDbType.RefCursor, null, ParameterDirection.Output);
        call.ExecuteNonQuery();
        using var returned = (SharpOraDataReader)c.Value!;
        AssertRow(returned, 500);
        if (async)
            await conn.CloseAsync();
        else
            conn.Close();
        Assert.All([a, b, returned], r =>
        {
            Assert.True(r.IsClosed);
            Assert.Throws<ObjectDisposedException>(() => r.Read());
        });
        conn.Open(); // the same session, from the pool
        Assert.Equal(1, Server.Logons);
        AssertUsable(conn);
        Assert.Contains(4, Server.ClosedCursors); // the REF CURSOR; the statements stay in the cache
    }

    [Fact]
    public void A_returned_cursor_is_never_read_on_another_session()
    {
        // the numbers of the cursors start again on each session: after the
        // connection has been opened again, number 2 is something else
        Numbers("select x", 0, 30);
        Numbers("select y", 700, 30);
        Server.Statement("begin open :c; end;", _ => new FakeResult { Out = [(0, Sequence(500, 30), 0)] });
        using var conn = Open();
        using var call = new SharpOraCommand("begin open :c; end;", conn);
        var c = call.Parameters.Add("c", SharpOraDbType.RefCursor, null, ParameterDirection.Output);
        call.ExecuteNonQuery();
        var returned = (SharpOraDataReader)c.Value!;
        conn.Close();
        conn.Open();
        using var x = Read(conn, "select x");
        using var y = Read(conn, "select y");
        Assert.Throws<ObjectDisposedException>(() => returned.Read());
        returned.Dispose();
        AssertRest(y, 700, 30);
        AssertUsable(conn);
    }

    [Fact]
    public void A_nested_cursor_ends_with_its_parent()
    {
        Server.Query("select nested", FakeQuery.Create([new("C", FakeType.Cursor)], [Sequence(500, 30)]));
        using var conn = Open();
        var parent = Read(conn, "select nested");
        Assert.True(parent.Read());
        var child = parent.GetDataReader(0);
        AssertRow(child, 500);
        AssertUsable(conn);
        AssertRow(child, 501);
        parent.Dispose();
        // the server closes it when the parent runs again and gives its number to another one
        Assert.Throws<ObjectDisposedException>(() => child.Read());
        AssertUsable(conn);
    }

    [Fact]
    public void Implicit_results_and_queries_can_be_open_together()
    {
        Server.Statement("begin results; end;", _ => new FakeResult { ImplicitResults = [Sequence(100, 25), Sequence(200, 25)] });
        Numbers("select a", 0, 25);
        using var conn = Open();
        using var results = Read(conn, "begin results; end;");
        AssertRow(results, 100);
        using var a = Read(conn, "select a");
        AssertRest(results, 101, 24);
        AssertRow(a, 0);
        Assert.True(results.NextResult());
        AssertRest(results, 200, 25);
        AssertRest(a, 1, 24);
        AssertUsable(conn);
    }

    [Fact]
    public void Cancel_and_close_of_one_command_leave_the_other_readers_alone()
    {
        Numbers("select a", 0, 30);
        Numbers("select b", 100, 30);
        using var conn = Open();
        using var first = new SharpOraCommand("select a", conn) { FetchSize = 10 };
        using var a = first.ExecuteReader();
        using var b = Read(conn, "select b");
        AssertRow(a, 0);
        first.Cancel(); // it is not running
        AssertRest(b, 100, 30);
        AssertRest(a, 1, 29);
        AssertUsable(conn);
    }

    [Fact]
    public void Close_connection_behavior_closes_the_other_readers_too()
    {
        Numbers("select a", 0, 30);
        Numbers("select b", 100, 30);
        using var conn = Open();
        var a = Read(conn, "select a");
        using var cmd = new SharpOraCommand("select b", conn);
        using (var b = cmd.ExecuteReader(CommandBehavior.CloseConnection))
            AssertRow(b, 100);
        Assert.Equal(ConnectionState.Closed, conn.State);
        Assert.True(a.IsClosed);
    }

    [Fact]
    public void Using_the_connection_from_two_threads_at_once_is_still_refused()
    {
        Numbers("select a", 0, 30);
        Server.Statement("begin wait; end;", _ => new FakeResult { WaitForBreak = true });
        using var conn = Open();
        using var a = Read(conn, "select a");
        using var waiting = new SharpOraCommand("begin wait; end;", conn);
        var running = Task.Run(() => waiting.ExecuteNonQuery(), Token);
        Assert.True(SpinWait.SpinUntil(() => Server.Log.Count == 2, TimeSpan.FromSeconds(10)));
        for (int i = 0; i < 10; i++)
            AssertRow(a, i); // already here
        var e = Assert.Throws<InvalidOperationException>(() => a.Read());
        Assert.Contains("concurrent", e.Message, StringComparison.Ordinal);
        waiting.Cancel();
        Assert.Equal(1013, Assert.Throws<SharpOraException>(() => running.GetAwaiter().GetResult()).Number);
        AssertRest(a, 10, 20);
        AssertUsable(conn);
    }
}

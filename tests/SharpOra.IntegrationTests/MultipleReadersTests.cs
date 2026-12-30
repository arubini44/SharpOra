using System.Data;
using System.Data.Common;
using Dapper;
using Oracle.ManagedDataAccess.Client;

namespace SharpOra.IntegrationTests;

/// <summary>Several readers open on one connection, together with other statements, commits and rollbacks.</summary>
public class MultipleReadersTests
{
    private static SharpOraDataReader Read(SharpOraConnection conn, string sql, int fetchSize = 10)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.FetchSize = fetchSize;
        return cmd.ExecuteReader();
    }

    private static string CreateNumbers(SharpOraConnection conn, TempSchema schema, int count)
    {
        var table = schema.CreateTable("id number primary key, name varchar2(30), doc clob");
        conn.Execute($"insert into {table} select level, 'name ' || level, rpad('d', 50, 'd') || level from dual connect by level <= {count}");
        return table;
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public async Task Readers_are_read_in_turns(string target)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await TestDb.OpenAsync(target);
        using var schema = new TempSchema(conn);
        var table = CreateNumbers(conn, schema, 250);
        using var a = Read(conn, $"select id, name from {table} order by id");
        using var b = Read(conn, $"select id, name from {table} order by id desc", fetchSize: 7);
        using var c = Read(conn, $"select id, doc from {table} order by id", fetchSize: 13); // LOBs need a define
        using var same = Read(conn, $"select id, name from {table} order by id", fetchSize: 100);
        for (int i = 1; i <= 250; i++)
        {
            Assert.True(await a.ReadAsync(ct));
            Assert.True(b.Read());
            Assert.True(await c.ReadAsync(ct));
            Assert.True(same.Read());
            Assert.Equal((i, 251 - i, i, i), (a.GetInt32(0), b.GetInt32(0), c.GetInt32(0), same.GetInt32(0)));
            Assert.Equal("name " + i, a.GetString(1));
            Assert.Equal("name " + (251 - i), b.GetString(1));
            Assert.Equal(new string('d', 50) + i, await c.GetFieldValueAsync<string>(1, ct));
        }
        Assert.False(a.Read() || b.Read() || c.Read() || same.Read());
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Rows_can_be_changed_while_they_are_read(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = CreateNumbers(conn, schema, 120);
        int read = 0;
        using (var reader = Read(conn, $"select id, name from {table} order by id"))
        {
            while (reader.Read())
            {
                read++;
                // each one commits; the reader still sees the rows as they were when it was opened
                Assert.Equal("name " + read, reader.GetString(1));
                Assert.Equal(1, conn.Execute($"update {table} set name = 'changed' where id = :id + 1", ("id", reader.GetInt32(0) % 120)));
            }
        }
        Assert.Equal(120, read);
        Assert.Equal(120m, conn.Scalar($"select count(*) from {table} where name = 'changed'"));
    }

    /// <summary>The same steps with both drivers: what a commit or a rollback does to an open reader is up to the database.</summary>
    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Transactions_end_while_readers_are_open_as_with_odp_net(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = CreateNumbers(conn, schema, 60);

        // rows read (or the error) after a commit or a rollback in the middle
        string Run(DbConnection c, bool commit, string sql)
        {
            using var tx = c.BeginTransaction();
            using var update = c.CreateCommand();
            update.CommandText = $"update {table} set name = name || '!' where id = 1";
            update.Transaction = tx;
            Assert.Equal(1, update.ExecuteNonQuery());
            using var cmd = c.CreateCommand();
            cmd.CommandText = sql;
            cmd.Transaction = tx;
            if (cmd is SharpOraCommand ours)
                ours.FetchSize = 10;
            else
                ((OracleCommand)cmd).FetchSize = 1; // bytes: one row at a time
            using var reader = cmd.ExecuteReader();
            Assert.True(reader.Read());
            if (commit)
                tx.Commit();
            else
                tx.Rollback();
            int rows = 1;
            try
            {
                while (reader.Read())
                    rows++;
            }
            catch (SharpOraException e)
            {
                return "error " + e.Number;
            }
            catch (OracleException e)
            {
                return "error " + e.Number;
            }
            return rows + " rows";
        }

        using var odp = new OracleConnection(TestDb.ConnectionString(target));
        odp.Open();
        foreach (bool commit in (bool[])[true, false])
        {
            foreach (var sql in (string[])[$"select id from {table} order by id", $"select id from {table} for update"])
            {
                var ours = Run(conn, commit, sql);
                Assert.Equal(Run(odp, commit, sql), ours);
                // a commit ends a reader that locks its rows, a rollback also
                // one opened after the transaction had changed something
                Assert.Equal(commit && !sql.EndsWith("update", StringComparison.Ordinal) ? "60 rows" : "error 1002", ours);
            }
        }
        Assert.Equal(1m, conn.Scalar("select 1 from dual"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void A_tree_is_walked_with_one_reader_per_level(string target)
    {
        using var conn = TestDb.Open(target, "Pooling=false");
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number primary key, parent number");
        conn.Execute($"insert into {table} select level, case when level > 1 then trunc((level + 1) / 3) end from dual connect by level <= 121");
        int nodes = 0, deepest = 0;
        void Walk(int parent, int depth)
        {
            deepest = Math.Max(deepest, depth);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = $"select id from {table} where parent = :p order by id";
            cmd.Parameters.Add("p", parent);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                nodes++;
                Walk(reader.GetInt32(0), depth + 1);
            }
        }
        for (int i = 0; i < 5; i++)
            Walk(1, 0);
        Assert.Equal(5 * 120, nodes);
        Assert.Equal(4, deepest);
        var open = (decimal)conn.Scalar("select count(*) from v$open_cursor where sid = sys_context('USERENV', 'SID') and cursor_type = 'OPEN' and sql_text like 'select id from SHO_T%'")!;
        Assert.InRange(open, 0m, 2m);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Returned_nested_and_implicit_cursors_are_open_together(string target)
    {
        using var conn = TestDb.Open(target, "Max Pool Size=1");
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            declare
              r sys_refcursor;
            begin
              open :c1 for select level from dual connect by level <= 40;
              open :c2 for select level + 100 from dual connect by level <= 40;
              open r for select level + 200 from dual connect by level <= 40;
              dbms_sql.return_result(r);
            end;
            """;
        cmd.FetchSize = 7;
        cmd.Parameters.Add("c1", SharpOraDbType.RefCursor, null, ParameterDirection.Output);
        cmd.Parameters.Add("c2", SharpOraDbType.RefCursor, null, ParameterDirection.Output);
        using var results = cmd.ExecuteReader();
        using var c1 = (SharpOraDataReader)cmd.Parameters["c1"].Value!;
        using var c2 = (SharpOraDataReader)cmd.Parameters["c2"].Value!;
        using var parents = Read(conn, "select level, cursor(select level * 1000 from dual connect by level <= 15) from dual connect by level <= 40");
        for (int i = 1; i <= 40; i++)
        {
            Assert.True(results.Read() && c1.Read() && c2.Read() && parents.Read());
            Assert.Equal((200 + i, i, 100 + i, i), (results.GetInt32(0), c1.GetInt32(0), c2.GetInt32(0), parents.GetInt32(0)));
            using var child = parents.GetDataReader(1);
            for (int j = 1; j <= 15; j++)
            {
                Assert.True(child.Read());
                Assert.Equal(j * 1000, child.GetInt32(0));
            }
            Assert.False(child.Read());
        }
        conn.Close();
        Assert.True(results.IsClosed && c1.IsClosed && c2.IsClosed && parents.IsClosed);
        conn.Open();
        Assert.Equal(1m, conn.Scalar("select 1 from dual"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Dapper_runs_commands_inside_an_unbuffered_query(string target)
    {
        using var conn = TestDb.Open(target);
        int n = 0;
        foreach (var id in conn.Query<int>("select level from dual connect by level <= 250", buffered: false))
        {
            n++;
            Assert.Equal(id * 2, conn.ExecuteScalar<int>("select :id * 2 from dual", new { id }));
            if (id == 200)
                break; // Dapper closes the reader
        }
        Assert.Equal(200, n);
        Assert.Equal(1, conn.ExecuteScalar<int>("select 1 from dual"));
    }
}

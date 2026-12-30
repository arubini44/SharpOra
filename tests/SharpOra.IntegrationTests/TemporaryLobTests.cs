namespace SharpOra.IntegrationTests;

/// <summary>Temporary LOBs in query results: how long the database keeps them.</summary>
public class TemporaryLobTests
{
    private static SharpOraDataReader Read(SharpOraConnection conn, string sql, int fetchSize = 10)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.FetchSize = fetchSize;
        return cmd.ExecuteReader();
    }

    /// <summary>Temporary LOBs of the session.</summary>
    private static decimal Count(SharpOraConnection conn)
    {
        // the first statement carries the requests to free
        conn.Scalar("select 1 from dual");
        return (decimal)conn.Scalar("select nvl(sum(cache_lobs + nocache_lobs + abstract_lobs), 0) from v$temporary_lobs where sid = sys_context('USERENV', 'SID')")!;
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Fetched_temporary_lobs_are_freed(string target)
    {
        using var conn = TestDb.Open(target, "Pooling=false");
        var before = Count(conn);
        for (int pass = 0; pass < 3; pass++)
        {
            using var reader = Read(conn, "select level, to_clob(rpad('x', 3000, 'x')) || rpad('y', 3000 + level, 'y') as c from dual connect by level <= 50");
            for (int i = 1; reader.Read(); i++)
            {
                if (pass == 0)
                    Assert.Equal(6000 + i, reader.GetString(1).Length);
                else if (pass == 1 && i == 25)
                    break; // the rest is never read
            }
        }
        Assert.Equal(before, Count(conn));
    }

    /// <summary>
    /// The same temporary LOB can be in several cells: it must stay readable
    /// for later rows, and for another reader, when the first ones are freed.
    /// </summary>
    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Shared_temporary_lobs_stay_until_the_last_row(string target)
    {
        using var conn = TestDb.Open(target, "Pooling=false");
        var function = TestDb.UniqueName("F");
        // larger than what is sent with the row
        conn.Execute($"create or replace function {function} return clob is c clob; begin for i in 1..40 loop c := c || rpad('x', 4000, 'x'); end loop; return c || 'z'; end;");
        try
        {
            var sql = $"with q as (select /*+ materialize */ {function} as c from dual) select c, c as d, l from q cross join (select level as l from dual connect by level <= 20)";
            using var other = Read(conn, sql);
            Assert.True(other.Read());
            using (var cmd = new SharpOraCommand(sql, conn) { FetchSize = 3 })
            using (var reader = cmd.ExecuteReader())
            {
                int rows = 0;
                for (; reader.Read(); rows++)
                {
                    Check(reader);
                    conn.Ping(); // carries the requests to free
                }
                Assert.Equal(20, rows);
            }
            conn.Ping();
            do
                Check(other);
            while (other.Read());
        }
        finally
        {
            conn.Execute($"drop function {function}");
        }

        static void Check(SharpOraDataReader reader)
        {
            for (int i = 0; i < 2; i++)
            {
                var value = reader.GetString(i);
                Assert.Equal(160_001, value.Length);
                Assert.Equal('z', value[^1]);
            }
        }
    }

    public static TheoryData<string, string, int> QueriesWithLobParameter
    {
        get
        {
            var data = new TheoryData<string, string, int>();
            foreach (var target in (string[])[TestDb.Primary, TestDb.Free])
            {
                foreach (int size in (int[])[1000, 100_000]) // sent with the row, or read afterwards
                {
                    data.Add(target, "select :c as c from dual", size);
                    data.Add(target, "select :c as c, level as l from dual connect by level <= 50", size);
                    data.Add(target, "select :c as c, :c as d, level as l from dual connect by level <= 50", size);
                    data.Add(target, "select :c || '' as c, level as l from dual connect by level <= 50", size);
                    data.Add(target, "select c, l from (select /*+ no_merge */ :c || '' as c from dual) cross join (select level as l from dual connect by level <= 50)", size);
                    data.Add(target, "with q as (select /*+ materialize */ :c || '' as c from dual) select c, l from q cross join (select level as l from dual connect by level <= 50)", size);
                    data.Add(target, "select to_clob('x') as c, level as l from dual connect by level <= 50 and dbms_lob.getlength(:c) + level > 0", 1);
                }
            }
            return data;
        }
    }

    /// <summary>The temporary LOB of a parameter is needed until the last row has been read.</summary>
    [Theory]
    [MemberData(nameof(QueriesWithLobParameter))]
    public void Lob_parameters_of_queries(string target, string sql, int size)
    {
        using var conn = TestDb.Open(target, "Pooling=false");
        var before = Count(conn);
        var text = new string('x', size);
        using (var cmd = new SharpOraCommand(sql, conn) { FetchSize = 3 })
        {
            cmd.Parameters.Add(new SharpOraParameter("c", SharpOraDbType.Clob) { Value = text });
            using var reader = cmd.ExecuteReader();
            int rows = 0;
            for (; reader.Read(); rows++)
            {
                Assert.Equal(text, reader.GetString(0));
                conn.Ping();
            }
            Assert.Equal(reader.FieldCount == 1 ? 1 : 50, rows);
        }
        Assert.Equal(before, Count(conn));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Lob_parameters_of_plsql(string target)
    {
        using var conn = TestDb.Open(target, "Pooling=false");
        var before = Count(conn);
        var text = new string('x', 100_000);
        using (var cmd = new SharpOraCommand("""
            declare
              copy clob := :c;
              changed clob := :io;
            begin
              open :r for select copy as c, cursor(select copy as d from dual connect by level <= 5) as n from dual connect by level <= 10;
              :o := copy;
              dbms_lob.writeappend(changed, 1, 'y'); -- directly on :io the server leaves a copy behind, with ODP.NET too
              :io := changed;
            end;
            """, conn) { FetchSize = 3 })
        {
            cmd.Parameters.Add(new SharpOraParameter("c", SharpOraDbType.Clob) { Value = text });
            var r = cmd.Parameters.Add("r", SharpOraDbType.RefCursor, null, System.Data.ParameterDirection.Output);
            var o = cmd.Parameters.Add("o", SharpOraDbType.Clob, null, System.Data.ParameterDirection.Output);
            var io = cmd.Parameters.Add("io", SharpOraDbType.Clob, text, System.Data.ParameterDirection.InputOutput);
            cmd.ExecuteNonQuery();
            Assert.Equal(text, o.Value);
            Assert.Equal(text + "y", io.Value);
            using var reader = (SharpOraDataReader)r.Value!;
            int rows = 0;
            for (; reader.Read(); rows++)
            {
                Assert.Equal(text, reader.GetString(0));
                using var nested = reader.GetDataReader(1);
                for (int i = 0; i < 5; i++)
                {
                    Assert.True(nested.Read());
                    Assert.Equal(text, nested.GetString(0));
                }
            }
            Assert.Equal(10, rows);
        }
        Assert.Equal(before, Count(conn));
    }
}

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

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Fetched_temporary_lobs_are_freed(string target)
    {
        using var conn = TestDb.Open(target, "Pooling=false");
        decimal Count()
        {
            // the first statement carries the requests to free
            conn.Scalar("select 1 from dual");
            return (decimal)conn.Scalar("select nvl(sum(cache_lobs + nocache_lobs + abstract_lobs), 0) from v$temporary_lobs where sid = sys_context('USERENV', 'SID')")!;
        }
        var before = Count();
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
        Assert.Equal(before, Count());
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
}

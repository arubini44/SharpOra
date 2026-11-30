using System.Data;
using System.Numerics;

namespace SharpOra.IntegrationTests;

public class QueryTests
{
    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Scalar_types(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select
              cast(123.45 as number(10,2))                                   as n,
              cast(-7 as number(5))                                          as i,
              'abc'                                                          as vc,
              cast('ab' as char(5))                                          as ch,
              date '2024-02-29'                                              as d,
              timestamp '2024-02-29 13:14:15.123456789'                      as ts,
              to_timestamp_tz('2024-06-01 12:30:00 +02:00', 'YYYY-MM-DD HH24:MI:SS TZH:TZM') as tstz,
              hextoraw('DEADBEEF')                                           as r,
              cast(1.5 as binary_float)                                      as bf,
              cast(2.25 as binary_double)                                    as bd,
              numtodsinterval(1.5, 'DAY')                                    as ids,
              cast(null as varchar2(10))                                     as nul,
              ''                                                             as empty_string
            from dual
            """;
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(13, r.FieldCount);
        Assert.Equal(123.45m, r.GetDecimal(0));
        Assert.Equal(typeof(decimal), r.GetFieldType(0));
        Assert.Equal(123.45m, r.GetValue(0));
        Assert.Equal(-7, r.GetInt32(1));
        Assert.Equal(-7L, r.GetInt64(1));
        Assert.Equal("abc", r.GetString(2));
        Assert.Equal("ab   ", r.GetString(3));
        Assert.Equal(new DateTime(2024, 2, 29), r.GetDateTime(4));
        Assert.Equal(new DateOnly(2024, 2, 29), r.GetFieldValue<DateOnly>(4));
        Assert.Equal(new DateTime(2024, 2, 29, 13, 14, 15).AddTicks(1234567), r.GetDateTime(5));
        var tstz = r.GetFieldValue<DateTimeOffset>(6);
        Assert.Equal(new DateTimeOffset(2024, 6, 1, 12, 30, 0, TimeSpan.FromHours(2)), tstz);
        Assert.Equal(TimeSpan.FromHours(2), tstz.Offset);
        Assert.Equal(typeof(DateTimeOffset), r.GetFieldType(6));
        Assert.Equal(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }, (byte[])r.GetValue(7));
        Assert.Equal(1.5f, r.GetFloat(8));
        Assert.Equal(typeof(float), r.GetFieldType(8));
        Assert.Equal(2.25, r.GetDouble(9));
        Assert.Equal(TimeSpan.FromHours(36), r.GetFieldValue<TimeSpan>(10));
        Assert.True(r.IsDBNull(11));
        Assert.Equal(DBNull.Value, r.GetValue(11));
        Assert.Null(r.GetFieldValue<string?>(11));
        Assert.Null(r.GetFieldValue<int?>(11));
        Assert.True(r.IsDBNull(12)); // Oracle treats '' as NULL
        Assert.False(r.Read());
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Column_metadata(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number(9) not null, name varchar2(50), amount number(12,3), created date, data clob, raw_col raw(16)");
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select id, name, amount, created, data, raw_col from {table}";
        using var r = cmd.ExecuteReader();
        Assert.False(r.HasRows);
        Assert.Equal(["ID", "NAME", "AMOUNT", "CREATED", "DATA", "RAW_COL"], Enumerable.Range(0, r.FieldCount).Select(r.GetName));
        Assert.Equal(["NUMBER", "VARCHAR2", "NUMBER", "DATE", "CLOB", "RAW"], Enumerable.Range(0, r.FieldCount).Select(r.GetDataTypeName));
        Assert.Equal(typeof(string), r.GetFieldType(4));
        Assert.Equal(1, r.GetOrdinal("name"));
        var st = r.GetSchemaTable();
        Assert.Equal(6, st.Rows.Count);
        Assert.Equal(50, st.Rows[1]["ColumnSize"]);
        Assert.Equal((short)12, st.Rows[2]["NumericPrecision"]);
        Assert.Equal((short)3, st.Rows[2]["NumericScale"]);
        Assert.Equal(false, st.Rows[0]["AllowDBNull"]);
        Assert.Equal(true, st.Rows[1]["AllowDBNull"]);
        Assert.False(r.Read());
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Large_result_set_needs_many_round_trips(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select level as n, rpad('x', mod(level, 200), 'y') as s, mod(level, 3) as m from dual connect by level <= 25000";
        cmd.FetchSize = 97;
        using var r = cmd.ExecuteReader();
        long count = 0, sum = 0;
        while (r.Read())
        {
            count++;
            long n = r.GetInt64(0);
            Assert.Equal(count, n);
            sum += n;
            int len = (int)(n % 200);
            Assert.Equal(len == 0 ? null : "x" + new string('y', len - 1), r.IsDBNull(1) ? null : r.GetString(1));
            Assert.Equal(n % 3, r.GetInt64(2));
        }
        Assert.Equal(25000, count);
        Assert.Equal(25000L * 25001 / 2, sum);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public async Task Large_result_set_async(string target)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await TestDb.OpenAsync(target);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select level as n, rpad('z', 1000, 'z') as pad from dual connect by level <= 5000";
        cmd.FetchSize = 500;
        await using var r = await cmd.ExecuteReaderAsync(ct);
        long sum = 0;
        int count = 0;
        while (await r.ReadAsync(ct))
        {
            sum += r.GetInt64(0);
            Assert.Equal(1000, r.GetString(1).Length);
            count++;
        }
        Assert.Equal(5000, count);
        Assert.Equal(5000L * 5001 / 2, sum);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Repeated_values_across_rows(string target)
    {
        // the server compresses columns equal to the previous row with a bit vector
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select trunc((level - 1) / 7) as grp, 'constant' as c, level as n, case when mod(level, 5) = 0 then null else 'v' end as maybe from dual connect by level <= 1000";
        cmd.FetchSize = 33;
        using var r = cmd.ExecuteReader();
        int n = 0;
        while (r.Read())
        {
            n++;
            Assert.Equal((n - 1) / 7, r.GetInt32(0));
            Assert.Equal("constant", r.GetString(1));
            Assert.Equal(n, r.GetInt32(2));
            Assert.Equal(n % 5 == 0, r.IsDBNull(3));
        }
        Assert.Equal(1000, n);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Number_edge_cases(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            select 0, -0, 1e-130, -1e-130, 9.99999999999999999999999999999999999999e125,
                   79228162514264337593543950335, 79228162514264337593543950336,
                   9223372036854775807, 9223372036854775808, 1/3, 0.1, -123.456
            from dual
            """;
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(0m, r.GetDecimal(0));
        Assert.Equal(0m, r.GetDecimal(1));
        Assert.Throws<OverflowException>(() => r.GetDecimal(2));
        Assert.Equal(1e-130, r.GetDouble(2));
        Assert.Equal(-1e-130, r.GetDouble(3));
        Assert.Equal(9.99999999999999999999999999999999999999e125, r.GetDouble(4));
        Assert.Equal(decimal.MaxValue, r.GetDecimal(5));
        Assert.Throws<OverflowException>(() => r.GetDecimal(6));
        Assert.Equal(BigInteger.Parse("79228162514264337593543950336"), r.GetFieldValue<BigInteger>(6));
        Assert.Equal(long.MaxValue, r.GetInt64(7));
        Assert.Throws<OverflowException>(() => r.GetInt64(8));
        Assert.Throws<OverflowException>(() => r.GetValue(9)); // 40 digits do not fit in decimal
        Assert.Equal("0.3333333333333333333333333333333333333333", r.GetString(9));
        Assert.Equal(1.0 / 3, r.GetDouble(9));
        Assert.Equal(0.1m, r.GetDecimal(10));
        Assert.Equal(0.1, r.GetDouble(10));
        Assert.Equal(-123.456m, r.GetDecimal(11));
        Assert.Throws<InvalidCastException>(() => r.GetInt32(11));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void National_characters(string target)
    {
        using var conn = TestDb.Open(target);
        var text = "ÃœnÃ¯cÃ¶dÃ© âœ“ æ—¥æœ¬èªž â‚¬ ðŸ˜€";
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select :t as t, length(:t) as l, n'x' || :t as concat from dual";
        cmd.Parameters.Add(new SharpOraParameter("t", SharpOraDbType.NVarchar2) { Value = text });
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(text, r.GetString(0));
        Assert.Equal("NVARCHAR2", r.GetDataTypeName(0));
        Assert.Equal(text.Length, r.GetInt32(1)); // UCS-2 code units, like .NET
        Assert.Equal("x" + text, r.GetString(2));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Database_character_set_text(string target)
    {
        // characters that exist in WE8MSWIN1252 and AL32UTF8
        using var conn = TestDb.Open(target);
        var text = "Ã Ã¨Ã©Ã¬Ã²Ã¹ Ã€Ãˆ â‚¬ ÃŸ Ã± Ã§ â€œquotedâ€ â€“ dash";
        Assert.Equal(text, conn.Scalar("select :t from dual", ("t", text)));
        Assert.Equal(text, conn.Scalar("select 'Ã Ã¨Ã©Ã¬Ã²Ã¹ Ã€Ãˆ â‚¬ ÃŸ Ã± Ã§ â€œquotedâ€ â€“ dash' from dual"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Rowid_and_urowid(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number");
        conn.Execute($"insert into {table} values (1)");
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select rowid, rowidtochar(rowid), cast(rowid as urowid) from {table}";
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        var rowid = r.GetString(0);
        Assert.Equal(18, rowid.Length);
        Assert.Equal(r.GetString(1), rowid);
        Assert.Equal(rowid, r.GetString(2));
        r.Close();
        Assert.Equal(1m, conn.Scalar($"select id from {table} where rowid = :r", ("r", rowid)));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Old_and_far_dates(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select date '1850-03-01', date '0001-01-01', date '9999-12-31', to_date('2024-03-31 02:30:00', 'YYYY-MM-DD HH24:MI:SS'), to_date('-4712-01-01', 'SYYYY-MM-DD') from dual";
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(new DateTime(1850, 3, 1), r.GetDateTime(0));
        Assert.Equal(new DateTime(1, 1, 1), r.GetDateTime(1));
        Assert.Equal(new DateTime(9999, 12, 31), r.GetDateTime(2));
        Assert.Equal(new DateTime(2024, 3, 31, 2, 30, 0), r.GetDateTime(3)); // DST gap in Europe: no conversion happens
        Assert.Throws<OverflowException>(() => r.GetDateTime(4));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Cursor_expression(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select 'parent' p, cursor(select level from dual connect by level <= 3) c from dual";
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal("parent", r.GetString(0));
        using var child = r.GetDataReader(1);
        var values = new List<int>();
        while (child.Read())
            values.Add(child.GetInt32(0));
        Assert.Equal([1, 2, 3], values);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Statement_cache_reuses_cursors(string target)
    {
        using var conn = TestDb.Open(target, "Pooling=false");
        for (int i = 0; i < 50; i++)
            Assert.Equal((decimal)i, conn.Scalar("select :i from dual", ("i", i)));
        // the same SQL text uses one parsed cursor: count the session's open cursors for it
        var open = conn.Scalar("select count(*) from v$open_cursor where sid = sys_context('USERENV', 'SID') and sql_text like 'select :i from dual%'");
        Assert.True((decimal)open! <= 2m);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Many_distinct_statements_do_not_leak_cursors(string target)
    {
        using var conn = TestDb.Open(target, "Pooling=false;Statement Cache Size=5");
        for (int i = 0; i < 400; i++)
            Assert.Equal((decimal)i, conn.Scalar($"select {i} from dual"));
        // closed cursors may stay in the server's session cursor cache: count only OPEN ones
        var open = (decimal)conn.Scalar("select count(*) from v$open_cursor where sid = sys_context('USERENV', 'SID') and cursor_type = 'OPEN' and sql_text like 'select % from dual%' and sql_text not like '%v$open_cursor%'")!;
        Assert.True(open <= 5, $"{open} cursors still open with a statement cache of 5");
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Reader_must_be_closed_before_next_command(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select 1 from dual";
        using var r = cmd.ExecuteReader();
        using var cmd2 = conn.CreateCommand();
        cmd2.CommandText = "select 2 from dual";
        Assert.Throws<InvalidOperationException>(() => cmd2.ExecuteScalar());
        r.Close();
        Assert.Equal(2m, cmd2.ExecuteScalar());
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Partially_read_reader_then_reexecute(string target)
    {
        using var conn = TestDb.Open(target);
        for (int round = 0; round < 3; round++)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "select level from dual connect by level <= 1000";
            cmd.FetchSize = 10;
            using var r = cmd.ExecuteReader();
            for (int i = 1; i <= 15; i++)
            {
                Assert.True(r.Read());
                Assert.Equal(i, r.GetInt32(0));
            }
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Closing_connection_with_open_reader_releases_it(string target)
    {
        // Max Pool Size=1: the next Open gets the same session back from the pool
        const string extra = "Pooling=true;Max Pool Size=1";
        for (int round = 0; round < 3; round++)
        {
            var conn = TestDb.Open(target, extra);
            var cmd = conn.CreateCommand();
            cmd.CommandText = "select level from dual connect by level <= 1000";
            cmd.FetchSize = 10;
            var r = cmd.ExecuteReader();
            Assert.True(r.Read());
            conn.Close();
            Assert.True(r.IsClosed);
            Assert.Throws<ObjectDisposedException>(() => r.Read());
            r.Dispose(); // no-op after the connection closed it
        }
        using var again = TestDb.Open(target, extra);
        Assert.Equal(7m, again.Scalar("select 7 from dual"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public async Task Closing_connection_async_with_open_reader_releases_it(string target)
    {
        var ct = TestContext.Current.CancellationToken;
        const string extra = "Pooling=true;Max Pool Size=1";
        for (int round = 0; round < 3; round++)
        {
            var conn = await TestDb.OpenAsync(target, extra);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "select level from dual connect by level <= 1000";
            cmd.FetchSize = 10;
            var r = await cmd.ExecuteReaderAsync(ct);
            Assert.True(await r.ReadAsync(ct));
            await conn.CloseAsync();
            Assert.True(r.IsClosed);
            await r.DisposeAsync();
        }
        await using var again = await TestDb.OpenAsync(target, extra);
        await using var check = again.CreateCommand();
        check.CommandText = "select 7 from dual";
        Assert.Equal(7m, await check.ExecuteScalarAsync(ct));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public async Task Async_describe_and_rows_spanning_many_packets(string target)
    {
        // A wide select list makes the describe info (and each row) larger than
        // one packet, so the async parser runs out of data mid-message and must
        // restart from its save point without corrupting state.
        var ct = TestContext.Current.CancellationToken;
        const int columns = 400;
        var select = string.Join(", ", Enumerable.Range(1, columns)
            .Select(i => $"level + {i} as a_long_column_alias_name_{i:D4}"));
        await using var conn = await TestDb.OpenAsync(target);
        for (int round = 0; round < 2; round++) // second round: cached statement
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"select {select} from dual connect by level <= 50";
            cmd.FetchSize = 20;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            Assert.Equal(columns, r.FieldCount);
            Assert.Equal("A_LONG_COLUMN_ALIAS_NAME_0400", r.GetName(columns - 1));
            int row = 0;
            while (await r.ReadAsync(ct))
            {
                row++;
                for (int c = 0; c < columns; c++)
                    Assert.Equal(row + c + 1, r.GetInt32(c));
            }
            Assert.Equal(50, row);
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Command_behavior_close_connection(string target)
    {
        var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select 1 from dual";
        using (var r = cmd.ExecuteReader(CommandBehavior.CloseConnection))
            Assert.True(r.Read());
        Assert.Equal(ConnectionState.Closed, conn.State);
    }
}

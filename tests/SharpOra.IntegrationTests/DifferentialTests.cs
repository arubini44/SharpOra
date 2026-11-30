using Oracle.ManagedDataAccess.Client;

namespace SharpOra.IntegrationTests;

/// <summary>
/// Runs the same SQL with SharpOra and with ODP.NET (Oracle.ManagedDataAccess.Core)
/// and asserts identical values and CLR types.
/// </summary>
public class DifferentialTests
{
    private static readonly string[] Expressions =
    [
        // NUMBER
        "0", "-0", "1", "-1", "0.1", "-0.1", "123.456", "-123.456", "1e-30", "-1e-30", "1e28", "1e-28",
        "99999999999999999999999999999", "-99999999999999999999999999999", "9223372036854775807", "-9223372036854775808",
        "12345678901234567890.123456789", "cast(1.5 as number(5,1))", "cast(7 as number(3))", "cast(3.14159 as float)",
        "cast(1/7 as number(20,19))", "power(2, 64)", "power(10, 27)", "-power(10,-27)",
        // binary floating point
        "cast(1.5 as binary_float)", "cast(-2.25 as binary_double)", "cast(0.1 as binary_double)", "cast(1e30 as binary_float)",
        // strings
        "'abc'", "cast('ab' as char(4))", "'àèìòù €'", "rpad('x', 4000, 'y')", "cast(null as varchar2(5))", "''",
        "n'nchar text'", "cast('x' as nchar(3))", "unistr('\\00e8\\20ac')",
        // dates
        "date '2024-02-29'", "date '1850-12-31'", "date '0001-01-01'", "date '9999-12-31'",
        "to_date('2024-10-27 02:30:00', 'YYYY-MM-DD HH24:MI:SS')", "to_date('2024-03-31 02:30:00', 'YYYY-MM-DD HH24:MI:SS')",
        "timestamp '2024-01-02 03:04:05.123456'", "timestamp '1899-12-31 23:59:59.999999'", "cast(timestamp '2024-01-02 03:04:05.5' as timestamp(1))",
        // raw
        "hextoraw('00FF10')", "cast(null as raw(10))", "utl_raw.cast_to_raw('hello')",
        // intervals
        "numtodsinterval(1.25, 'DAY')", "interval '-3 04:05:06.7' day to second",
        // lobs
        "to_clob('small clob')", "to_clob(rpad('c', 4000, 'c')) || to_clob(rpad('d', 4000, 'd'))", "to_blob(hextoraw('0102'))",
        "empty_clob()", "to_nclob('nclob €')",
    ];

    public static TheoryData<string, string> Cases()
    {
        var data = new TheoryData<string, string>();
        foreach (var e in Expressions)
            data.Add(TestDb.Primary, e);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void Same_value_as_odp_net(string target, string expression)
    {
        var cs = TestDb.ConnectionString(target);
        var sql = $"select {expression} as v from dual";

        object? odpValue;
        Type odpType;
        Exception? odpError = null;
        using (var odp = new OracleConnection(ToOdpConnectionString(cs)))
        {
            odp.Open();
            using var cmd = odp.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            Assert.True(r.Read());
            odpType = r.GetFieldType(0);
            try
            {
                odpValue = r.GetValue(0);
            }
            catch (Exception e) when (e is InvalidCastException or OverflowException)
            {
                odpValue = null;
                odpError = e;
            }
        }

        using var conn = TestDb.Open(target);
        using var cmd2 = conn.CreateCommand();
        cmd2.CommandText = sql;
        using var r2 = cmd2.ExecuteReader();
        Assert.True(r2.Read());
        var type = r2.GetFieldType(0);
        if (odpError is not null)
        {
            // ODP.NET cannot represent the value either: SharpOra must fail too, never return a different value
            Assert.ThrowsAny<Exception>(() => r2.GetValue(0));
            return;
        }
        var value = r2.GetValue(0);

        // Documented difference: ODP.NET narrows NUMBER(p,s) columns to
        // short/int/long/float/double depending on precision and scale;
        // SharpOra always returns decimal (lossless). Values must be equal.
        if (type == typeof(decimal) && odpType != typeof(decimal) && odpValue is IConvertible)
        {
            Assert.Equal(Convert.ToDecimal(odpValue, System.Globalization.CultureInfo.InvariantCulture), value);
            return;
        }
        Assert.Equal(odpType, type);
        Assert.Equal(odpValue, value);
    }

    private static string ToOdpConnectionString(string sharpOra)
    {
        var b = new SharpOraConnectionStringBuilder(sharpOra);
        return $"Data Source={b.DataSource};User Id={b.UserId};Password={b.Password};Pooling=false";
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Bound_values_are_stored_identically(string target)
    {
        var cs = TestDb.ConnectionString(target);
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("drv varchar2(10), n number, d date, ts timestamp, s varchar2(100), r raw(20)");
        var values = new object?[] { 1234.5678m, new DateTime(2024, 7, 8, 9, 10, 11), new DateTime(2024, 7, 8, 9, 10, 11, 250), "text àè €", new byte[] { 1, 2, 3 } };

        using (var odp = new OracleConnection(ToOdpConnectionString(cs)))
        {
            odp.Open();
            using var cmd = odp.CreateCommand();
            cmd.BindByName = true;
            cmd.CommandText = $"insert into {table} values ('odp', :n, :d, :ts, :s, :r)";
            cmd.Parameters.Add("n", OracleDbType.Decimal).Value = values[0];
            cmd.Parameters.Add("d", OracleDbType.Date).Value = values[1];
            cmd.Parameters.Add("ts", OracleDbType.TimeStamp).Value = values[2];
            cmd.Parameters.Add("s", OracleDbType.Varchar2).Value = values[3];
            cmd.Parameters.Add("r", OracleDbType.Raw).Value = values[4];
            cmd.ExecuteNonQuery();
        }
        conn.Execute($"insert into {table} values ('sharpora', :n, :d, :ts, :s, :r)",
            ("n", values[0]), ("d", values[1]), ("ts", values[2]), ("s", values[3]), ("r", values[4]));

        // compare the stored bytes (DUMP) of both rows
        using var cmd2 = conn.CreateCommand();
        cmd2.CommandText = $"select dump(n), dump(d), dump(ts), dump(s), dump(r) from {table} order by drv";
        using var r = cmd2.ExecuteReader();
        Assert.True(r.Read());
        var odpDump = Enumerable.Range(0, 5).Select(r.GetString).ToArray();
        Assert.True(r.Read());
        var sharpDump = Enumerable.Range(0, 5).Select(r.GetString).ToArray();
        Assert.Equal(odpDump, sharpDump);
    }
}

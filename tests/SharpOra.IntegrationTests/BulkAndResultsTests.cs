using System.Data;

namespace SharpOra.IntegrationTests;

/// <summary>Array binding, implicit results, schema-only execution and fetch sizes against a real database.</summary>
public class BulkAndResultsTests
{
    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Array_binding_inserts_updates_and_deletes(string target)
    {
        const int Count = 5000;
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number(9) primary key, name varchar2(200), created timestamp, amount number(12,2)");
        var ids = Enumerable.Range(0, Count).ToArray();
        var names = ids.Select(i => i % 10 == 3 ? null : "n\u00e0me " + new string('x', i % 150)).ToArray();
        var dates = ids.Select(i => new DateTime(2024, 1, 1).AddMilliseconds(i)).ToArray();
        var amounts = ids.Select(i => i % 7 == 0 ? (decimal?)null : i / 100m).ToArray();
        using (var cmd = new SharpOraCommand($"insert into {table} values (:id, :name, :created, :amount)", conn) { ArrayBindCount = Count })
        {
            cmd.Parameters.Add("id", ids);
            cmd.Parameters.Add("name", names);
            cmd.Parameters.Add("created", dates);
            cmd.Parameters.Add("amount", amounts);
            Assert.Equal(Count, cmd.ExecuteNonQuery());
        }
        using (var cmd = new SharpOraCommand($"select id, name, created, amount from {table} order by id", conn))
        using (var r = cmd.ExecuteReader()) // adaptive fetch size
        {
            for (int i = 0; i < Count; i++)
            {
                Assert.True(r.Read());
                Assert.Equal(i, r.GetInt32(0));
                Assert.Equal(names[i], r.GetFieldValue<string?>(1));
                Assert.Equal(dates[i], r.GetDateTime(2));
                Assert.Equal(amounts[i], r.GetFieldValue<decimal?>(3));
            }
            Assert.False(r.Read());
        }
        using (var cmd = new SharpOraCommand($"update {table} set amount = 1 where id between :a and :b", conn) { ArrayBindCount = 2 })
        {
            cmd.Parameters.Add("a", new[] { 0, 100 });
            cmd.Parameters.Add("b", new[] { 9, 119 });
            Assert.Equal(30, cmd.ExecuteNonQuery()); // the total of all executions
        }
        using (var cmd = new SharpOraCommand($"delete from {table} where id = :id", conn) { ArrayBindCount = 3 })
        {
            cmd.Parameters.Add("id", new[] { 1, 2, -1 });
            Assert.Equal(2, cmd.ExecuteNonQuery());
        }
        Assert.Equal((decimal)(Count - 2), conn.Scalar($"select count(*) from {table}"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Array_binding_with_lobs_and_long_strings(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number(9), c clob, b blob, s clob");
        string?[] clobs = ["short", null, new string('\u20ac', 100_000)];
        byte[]?[] blobs = [[1, 2, 3], new byte[200_000], null];
        string?[] strings = [new string('z', 10_000), "x", null];
        using (var cmd = new SharpOraCommand($"insert into {table} values (:id, :c, :b, :s)", conn) { ArrayBindCount = 3 })
        {
            cmd.Parameters.Add("id", new[] { 0, 1, 2 });
            cmd.Parameters.Add("c", SharpOraDbType.Clob, clobs, ParameterDirection.Input);
            cmd.Parameters.Add("b", SharpOraDbType.Blob, blobs, ParameterDirection.Input);
            cmd.Parameters.Add("s", strings);
            Assert.Equal(3, cmd.ExecuteNonQuery());
        }
        using var query = new SharpOraCommand($"select c, b, s from {table} order by id", conn);
        using var r = query.ExecuteReader();
        for (int i = 0; i < 3; i++)
        {
            Assert.True(r.Read());
            Assert.Equal(clobs[i], r.GetFieldValue<string?>(0));
            Assert.Equal(blobs[i], r.IsDBNull(1) ? null : r.GetFieldValue<byte[]>(1));
            Assert.Equal(strings[i], r.GetFieldValue<string?>(2));
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Failed_array_binding_is_rolled_back(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number(9) primary key");
        using (var cmd = new SharpOraCommand($"insert into {table} values (:id)", conn) { ArrayBindCount = 4 })
        {
            cmd.Parameters.Add("id", new[] { 1, 2, 2, 3 });
            var e = Assert.Throws<SharpOraException>(() => cmd.ExecuteNonQuery());
            Assert.Equal(1, e.Number);
            Assert.Equal(2, e.Offset);
        }
        conn.Execute($"insert into {table} values (9)"); // commits
        Assert.Equal(1m, conn.Scalar($"select count(*) from {table}"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Implicit_results(string target)
    {
        const string Block = """
            declare
              c1 sys_refcursor;
              c2 sys_refcursor;
            begin
              open c1 for select level as n from dual connect by level <= 250;
              dbms_sql.return_result(c1);
              open c2 for select 'b' as text, to_clob('clob') as body from dual;
              dbms_sql.return_result(c2);
            end;
            """;
        foreach (int cacheSize in (int[])[20, 0])
        {
            using var conn = TestDb.Open(target, $"Pooling=false;Statement Cache Size={cacheSize}");
            for (int pass = 0; pass < 2; pass++)
            {
                using var cmd = new SharpOraCommand(Block, conn);
                using var r = cmd.ExecuteReader();
                for (int i = 1; i <= 250; i++)
                {
                    Assert.True(r.Read());
                    Assert.Equal(i, r.GetInt32(0));
                }
                Assert.False(r.Read());
                Assert.True(r.NextResult());
                Assert.Equal("TEXT", r.GetName(0));
                Assert.True(r.Read());
                Assert.Equal("b", r.GetString(0));
                Assert.Equal("clob", r.GetString(1));
                Assert.False(r.NextResult());
            }
            Assert.Equal(1m, conn.Scalar("select 1 from dual"));
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Schema_only(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = new SharpOraCommand("select :p as n, cast('x' as varchar2(30)) as v, to_clob('c') as c from dual where :p > 0", conn);
        for (int pass = 0; pass < 2; pass++)
        {
            cmd.Parameters.Clear();
            using (var r = cmd.ExecuteReader(CommandBehavior.SchemaOnly))
            {
                Assert.Equal(["N", "V", "C"], Enumerable.Range(0, r.FieldCount).Select(r.GetName));
                Assert.False(r.Read());
            }
            cmd.Parameters.Add("p", 5);
            using var data = cmd.ExecuteReader();
            Assert.True(data.Read());
            Assert.Equal(5, data.GetInt32(0));
            Assert.Equal("c", data.GetString(2));
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Single_row_of_skip_locked_locks_one_row(string target)
    {
        using var conn = TestDb.Open(target, "Pooling=false");
        using var other = TestDb.Open(target, "Pooling=false");
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number(9)");
        conn.Execute($"insert into {table} select level from dual connect by level <= 10");
        using var tx = conn.BeginTransaction();
        using var tx2 = other.BeginTransaction();
        Assert.NotNull(conn.Scalar($"select id from {table} for update skip locked"));
        using var cmd = new SharpOraCommand($"select id from {table} for update skip locked", other);
        using var r = cmd.ExecuteReader();
        int free = 0;
        while (r.Read())
            free++;
        Assert.Equal(9, free);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Strings_of_different_lengths_find_the_same_rows(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("s varchar2(4000), c char(10)");
        int[] lengths = [1, 8, 9, 32, 33, 500, 501, 1000, 1001, 4000, 5];
        foreach (int length in lengths)
            conn.Execute($"insert into {table} values (:s, 'ab')", ("s", new string('s', length)));
        foreach (int length in lengths)
            Assert.Equal((decimal)length, conn.Scalar($"select length(s) from {table} where s = :s", ("s", new string('s', length))));
    }
}

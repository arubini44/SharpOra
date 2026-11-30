using System.Data;

namespace SharpOra.IntegrationTests;

public class BindAndDmlTests
{
    public static TheoryData<string, string, object, object> RoundTripValues()
    {
        var data = new TheoryData<string, string, object, object>();
        foreach (var target in new[] { TestDb.Primary, TestDb.Free })
        {
            data.Add(target, "string", "hello", "hello");
            data.Add(target, "string 4000", new string('a', 4000), new string('a', 4000));
            data.Add(target, "int", 42, 42m);
            data.Add(target, "long", long.MinValue, (decimal)long.MinValue);
            data.Add(target, "decimal", 1234567890.0123456789m, 1234567890.0123456789m);
            data.Add(target, "double", 0.1, 0.1m);
            data.Add(target, "float", 0.1f, 0.1m);
            data.Add(target, "bool", true, 1m);
            data.Add(target, "date", new DateTime(2024, 1, 2, 3, 4, 5), new DateTime(2024, 1, 2, 3, 4, 5));
            data.Add(target, "timestamp", new DateTime(2024, 1, 2, 3, 4, 5, 678), new DateTime(2024, 1, 2, 3, 4, 5, 678));
            data.Add(target, "dateonly", new DateOnly(1900, 2, 28), new DateTime(1900, 2, 28));
            data.Add(target, "bytes", new byte[] { 0, 1, 2, 255 }, new byte[] { 0, 1, 2, 255 });
            data.Add(target, "guid", new Guid("00112233-4455-6677-8899-aabbccddeeff"), new Guid("00112233-4455-6677-8899-aabbccddeeff").ToByteArray());
            data.Add(target, "timespan", new TimeSpan(1, 2, 3, 4, 500), new TimeSpan(1, 2, 3, 4, 500));
            data.Add(target, "dto", new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.FromHours(-5)), new DateTimeOffset(2024, 5, 6, 7, 8, 9, TimeSpan.FromHours(-5)));
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(RoundTripValues))]
    public void Bind_round_trip(string target, string name, object value, object expected)
    {
        _ = name;
        using var conn = TestDb.Open(target);
        var result = conn.Scalar("select :v from dual", ("v", value));
        Assert.Equal(expected, result);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Null_binds(string target)
    {
        using var conn = TestDb.Open(target);
        Assert.Equal(DBNull.Value, conn.Scalar("select :v from dual", ("v", null)));
        Assert.Equal(DBNull.Value, conn.Scalar("select :v from dual", ("v", DBNull.Value)));
        Assert.Equal(1m, conn.Scalar("select case when :v is null then 1 else 0 end from dual", ("v", "")));
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select nvl(:n, -1) from dual";
        cmd.Parameters.Add(new SharpOraParameter("n", SharpOraDbType.Int32) { Value = DBNull.Value });
        Assert.Equal(-1m, cmd.ExecuteScalar());
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Bind_by_name_is_case_insensitive_and_ignores_colon(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select :Alpha || :beta || :alpha from dual";
        cmd.Parameters.Add(":BETA", "2");
        cmd.Parameters.Add("alpha", "1");
        Assert.Equal("121", cmd.ExecuteScalar());
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Bind_by_position(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.BindByName = false;
        cmd.CommandText = "select :a || :b || :a from dual";
        cmd.Parameters.Add("x", "1");
        cmd.Parameters.Add("y", "2");
        cmd.Parameters.Add("z", "3");
        Assert.Equal("123", cmd.ExecuteScalar());
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Missing_parameter_is_reported(string target)
    {
        using var conn = TestDb.Open(target);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "select :a from dual";
        var e = Assert.Throws<SharpOraException>(() => cmd.ExecuteScalar());
        Assert.Equal(1008, e.Number);
        Assert.Equal(1m, conn.Scalar("select 1 from dual")); // connection still usable
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Dml_affected_rows_and_autocommit(string target)
    {
        using var conn = TestDb.Open(target);
        using var other = TestDb.Open(target, "Pooling=false");
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number primary key, name varchar2(100), amount number(12,2), created timestamp");
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"insert into {table} (id, name, amount, created) values (:id, :name, :amount, :created)";
            for (int i = 1; i <= 10; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.Add("id", i);
                cmd.Parameters.Add("name", "name " + i);
                cmd.Parameters.Add("amount", i * 1.25m);
                cmd.Parameters.Add("created", new DateTime(2024, 1, i, 10, 0, 0, 123));
                Assert.Equal(1, cmd.ExecuteNonQuery());
            }
        }
        // autocommit outside a transaction: visible from another session
        Assert.Equal(10m, other.Scalar($"select count(*) from {table}"));
        Assert.Equal(4, conn.Execute($"update {table} set amount = amount * 2 where id <= :n", ("n", 4)));
        Assert.Equal(2, conn.Execute($"delete from {table} where id > :n", ("n", 8)));
        Assert.Equal(0, conn.Execute($"delete from {table} where id > 100"));
        Assert.Equal(8m, conn.Scalar($"select count(*) from {table}"));
        Assert.Equal(new DateTime(2024, 1, 3, 10, 0, 0, 123), conn.Scalar($"select created from {table} where id = 3"));
        Assert.Equal(-1, conn.Execute($"select * from {table}"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Transactions(string target)
    {
        using var conn = TestDb.Open(target);
        using var other = TestDb.Open(target, "Pooling=false");
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number");

        using (var tx = conn.BeginTransaction())
        {
            conn.Execute($"insert into {table} values (1)");
            Assert.Equal(1m, conn.Scalar($"select count(*) from {table}"));
            Assert.Equal(0m, other.Scalar($"select count(*) from {table}"));
            tx.Rollback();
        }
        Assert.Equal(0m, conn.Scalar($"select count(*) from {table}"));

        using (var tx = conn.BeginTransaction())
        {
            conn.Execute($"insert into {table} values (2)");
            tx.Commit();
        }
        Assert.Equal(1m, other.Scalar($"select count(*) from {table}"));

        using (conn.BeginTransaction())
        {
            conn.Execute($"insert into {table} values (3)");
            // disposed without commit: rolled back
        }
        Assert.Equal(1m, other.Scalar($"select count(*) from {table}"));
        Assert.Throws<InvalidOperationException>(() =>
        {
            using var t1 = conn.BeginTransaction();
            using var t2 = conn.BeginTransaction();
        });
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public async Task Transactions_async(string target)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var conn = await TestDb.OpenAsync(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number");
        await using (var tx = await conn.BeginTransactionAsync(ct))
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"insert into {table} values (1)";
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync(ct));
            await tx.CommitAsync(ct);
        }
        Assert.Equal(1m, conn.Scalar($"select count(*) from {table}"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Serializable_transaction(string target)
    {
        using var conn = TestDb.Open(target);
        using var tx = conn.BeginTransaction(IsolationLevel.Serializable);
        Assert.Equal(IsolationLevel.Serializable, tx.IsolationLevel);
        Assert.Equal(1m, conn.Scalar("select 1 from dual"));
        tx.Commit();
        Assert.Throws<ArgumentException>(() => conn.BeginTransaction(IsolationLevel.ReadUncommitted));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Select_for_update_skip_locked(string target)
    {
        using var setup = TestDb.Open(target, "Pooling=false");
        using var schema = new TempSchema(setup);
        var table = schema.CreateTable("id number primary key, status varchar2(10)");
        for (int i = 1; i <= 6; i++)
            setup.Execute($"insert into {table} values (:i, 'NEW')", ("i", i));

        using var worker1 = TestDb.Open(target, "Pooling=false");
        using var worker2 = TestDb.Open(target, "Pooling=false");
        var sql = $"select id from {table} where status = 'NEW' and rownum <= 3 order by id for update skip locked";

        using var tx1 = worker1.BeginTransaction();
        var first = ReadIds(worker1, sql);
        Assert.Equal(3, first.Count);

        using var tx2 = worker2.BeginTransaction();
        var second = ReadIds(worker2, $"select id from {table} where status = 'NEW' for update skip locked");
        Assert.Equal(3, second.Count);
        Assert.Empty(first.Intersect(second));

        foreach (var id in first)
            worker1.Execute($"update {table} set status = 'DONE' where id = :id", ("id", id));
        tx1.Commit();
        tx2.Rollback();
        Assert.Equal(3m, setup.Scalar($"select count(*) from {table} where status = 'DONE'"));

        static List<int> ReadIds(SharpOraConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            using var r = cmd.ExecuteReader();
            var ids = new List<int>();
            while (r.Read())
                ids.Add(r.GetInt32(0));
            return ids;
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Dml_returning_into(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number generated by default as identity, name varchar2(20), created date default sysdate");
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"insert into {table} (name) values (:name) returning id, name, created into :id, :out_name, :created";
        cmd.Parameters.Add("name", "first");
        cmd.Parameters.Add(new SharpOraParameter("id", SharpOraDbType.Int64) { Direction = ParameterDirection.Output });
        cmd.Parameters.Add(new SharpOraParameter("out_name", SharpOraDbType.Varchar2) { Direction = ParameterDirection.Output, Size = 20 });
        cmd.Parameters.Add(new SharpOraParameter("created", SharpOraDbType.Date) { Direction = ParameterDirection.Output });
        Assert.Equal(1, cmd.ExecuteNonQuery());
        Assert.IsType<long>(cmd.Parameters["id"].Value);
        var id = (long)cmd.Parameters["id"].Value!;
        Assert.Equal("first", cmd.Parameters["out_name"].Value);
        Assert.IsType<DateTime>(cmd.Parameters["created"].Value);
        cmd.Parameters["name"].Value = "second";
        cmd.ExecuteNonQuery();
        Assert.Equal(id + 1, (long)cmd.Parameters["id"].Value!);
        Assert.Equal("second", cmd.Parameters["out_name"].Value);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Long_string_into_clob_column_with_sql(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number, c clob");
        var text = string.Concat(Enumerable.Range(0, 20000).Select(i => (char)('a' + i % 26)));
        conn.Execute($"insert into {table} values (1, :c)", ("c", text));
        Assert.Equal(text, conn.Scalar($"select c from {table}"));
    }
}

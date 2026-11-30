using System.Data;
using Dapper;

namespace SharpOra.IntegrationTests;

public class DapperTests
{
    public sealed class Item
    {
        public int Id { get; set; }
        public string? Name { get; set; }
        public decimal Amount { get; set; }
        public DateTime Created { get; set; }
        public long? Optional { get; set; }
        public bool Active { get; set; }
        public string? Notes { get; set; }
        public byte[]? Payload { get; set; }
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Execute_and_query_with_typed_results(string target)
    {
        using var conn = TestDb.Open(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number(9) primary key, name varchar2(50), amount number(12,2), created date, optional number(18), active number(1), notes clob, payload blob");

        var items = Enumerable.Range(1, 20).Select(i => new Item
        {
            Id = i,
            Name = "item " + i,
            Amount = i * 10.5m,
            Created = new DateTime(2024, 1, 1).AddDays(i),
            Optional = i % 2 == 0 ? i * 1000L : null,
            Active = i % 3 == 0,
            Notes = i == 7 ? new string('n', 50_000) : "note " + i,
            Payload = i == 7 ? new byte[70_000] : [(byte)i],
        }).ToList();

        int inserted = conn.Execute($"insert into {table} values (:Id, :Name, :Amount, :Created, :Optional, :Active, :Notes, :Payload)", items);
        Assert.Equal(20, inserted);

        var all = conn.Query<Item>($"select id, name, amount, created, optional, active, notes, payload from {table} order by id").ToList();
        Assert.Equal(20, all.Count);
        for (int i = 0; i < 20; i++)
        {
            Assert.Equal(items[i].Id, all[i].Id);
            Assert.Equal(items[i].Name, all[i].Name);
            Assert.Equal(items[i].Amount, all[i].Amount);
            Assert.Equal(items[i].Created, all[i].Created);
            Assert.Equal(items[i].Optional, all[i].Optional);
            Assert.Equal(items[i].Active, all[i].Active);
            Assert.Equal(items[i].Notes, all[i].Notes);
            Assert.Equal(items[i].Payload, all[i].Payload);
        }

        var one = conn.QuerySingle<Item>($"select * from {table} where id = :id", new { id = 5 });
        Assert.Equal("item 5", one.Name);
        Assert.Equal(20, conn.ExecuteScalar<int>($"select count(*) from {table}"));
        Assert.Equal(new[] { 1, 2, 3 }, conn.Query<int>($"select id from {table} where id in :ids order by id".Replace("in :ids", "in (:a, :b, :c)"), new { a = 1, b = 2, c = 3 }));
        dynamic row = conn.QueryFirst($"select id, name from {table} where id = :id", new { id = 9 });
        Assert.Equal(9m, (decimal)row.ID);
        Assert.Equal("item 9", (string)row.NAME);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Dynamic_parameters_with_output(string target)
    {
        using var conn = TestDb.Open(target);
        var p = new DynamicParameters();
        p.Add("a", 20);
        p.Add("b", 22);
        p.Add("sum", dbType: DbType.Int32, direction: ParameterDirection.Output);
        p.Add("text", dbType: DbType.String, direction: ParameterDirection.Output, size: 100);
        conn.Execute("begin :sum := :a + :b; :text := 'sum is ' || :sum; end;", p);
        Assert.Equal(42, p.Get<int>("sum"));
        Assert.Equal("sum is 42", p.Get<string>("text"));
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public async Task Async_api_and_transactions(string target)
    {
        await using var conn = await TestDb.OpenAsync(target);
        using var schema = new TempSchema(conn);
        var table = schema.CreateTable("id number, name varchar2(20)");
        using (var tx = conn.BeginTransaction())
        {
            await conn.ExecuteAsync($"insert into {table} values (:id, :name)", new { id = 1, name = "one" }, tx);
            tx.Rollback();
        }
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>($"select count(*) from {table}"));
        await conn.ExecuteAsync($"insert into {table} values (:id, :name)", new[] { new { id = 1, name = "one" }, new { id = 2, name = "two" } });
        var names = (await conn.QueryAsync<string>($"select name from {table} order by id")).ToList();
        Assert.Equal(["one", "two"], names);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Multi_mapping(string target)
    {
        using var conn = TestDb.Open(target);
        var result = conn.Query<Item, Item, (Item, Item)>(
            "select 1 as id, 'a' as name, 2 as id, 'b' as name from dual",
            (a, b) => (a, b),
            splitOn: "id").Single();
        Assert.Equal("a", result.Item1.Name);
        Assert.Equal(2, result.Item2.Id);
    }
}

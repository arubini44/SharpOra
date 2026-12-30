using System.Data;
using System.Data.Common;

namespace SharpOra.IntegrationTests;

public class DataAdapterTests
{
    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Table_is_filled_changed_and_written_back(string target)
    {
        using var conn = TestDb.Open(target);
        var name = TestDb.UniqueName("ADAPTER");
        conn.Execute($"create table {name} (id number(9) primary key, name varchar2(50) not null, amount number, day date, note clob)");
        try
        {
            for (int i = 1; i <= 250; i++)
                conn.Execute($"insert into {name} values (:i, 'name ' || :i, :i / 4, date '2024-01-01' + :i, 'note ' || :i)", ("i", i));

            using var adapter = new SharpOraDataAdapter($"select * from {name} order by id", conn);
            var table = new DataTable();
            Assert.Equal(250, adapter.Fill(table));
            Assert.Equal([typeof(decimal), typeof(string), typeof(decimal), typeof(DateTime), typeof(string)], table.Columns.Cast<DataColumn>().Select(c => c.DataType));
            Assert.Equal([10m, "name 10", 2.5m, new DateTime(2024, 1, 11), "note 10"], table.Rows[9].ItemArray);

            adapter.InsertCommand = Command($"insert into {name} (id, name, amount) values (:id, :name, :amount)", "id", "name", "amount");
            adapter.UpdateCommand = Command($"update {name} set name = :name, amount = :amount where id = :id", "id", "name", "amount");
            adapter.DeleteCommand = Command($"delete from {name} where id = :id", "id");
            table.Rows[0]["name"] = "changed";
            table.Rows[1]["amount"] = DBNull.Value;
            table.Rows[2].Delete();
            table.Rows.Add(1000m, "new", 1.5m);
            Assert.Equal(4, adapter.Update(table));

            var after = new DataSet();
            using var again = SharpOraFactory.Instance.CreateDataAdapter();
            using var select = conn.CreateCommand();
            select.CommandText = $"select id, name, amount from {name} where id in (1, 2, 3, 1000) order by id";
            again.SelectCommand = select;
            Assert.Equal(3, again.Fill(after, "Changed"));
            var rows = after.Tables["Changed"]!.Rows;
            Assert.Equal([1m, "changed", 0.25m], rows[0].ItemArray);
            Assert.Equal([2m, "name 2", DBNull.Value], rows[1].ItemArray);
            Assert.Equal([1000m, "new", 1.5m], rows[2].ItemArray);
        }
        finally
        {
            conn.Execute($"drop table {name} purge");
        }

        SharpOraCommand Command(string sql, params string[] columns)
        {
            var command = new SharpOraCommand(sql, conn);
            foreach (var column in columns)
                command.Parameters.Add(new SharpOraParameter { ParameterName = column, SourceColumn = column });
            return command;
        }
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public void Closed_connection_is_opened_for_the_call(string target)
    {
        using var conn = new SharpOraConnection(TestDb.ConnectionString(target));
        using DbDataAdapter adapter = new SharpOraDataAdapter("select level as n from dual connect by level <= 3", conn);
        var table = new DataTable();
        Assert.Equal(3, adapter.Fill(table));
        Assert.Equal(ConnectionState.Closed, conn.State);
    }

    [Theory]
    [MemberData(nameof(TestDb.Targets), MemberType = typeof(TestDb))]
    public async Task Savepoints_undo_a_part_of_a_transaction(string target)
    {
        var ct = TestContext.Current.CancellationToken;
        using var conn = TestDb.Open(target);
        var name = TestDb.UniqueName("SAVEPOINT");
        conn.Execute($"create table {name} (id number)");
        try
        {
            await using (var tx = (SharpOraTransaction)await conn.BeginTransactionAsync(ct))
            {
                conn.Execute($"insert into {name} values (1)");
                tx.Save("first");
                conn.Execute($"insert into {name} values (2)");
                await tx.SaveAsync("not a plain name", ct);
                conn.Execute($"insert into {name} values (3)");
                await tx.RollbackAsync("not a plain name", ct);
                Assert.Equal(2m, conn.Scalar($"select count(*) from {name}"));
                tx.Rollback("FIRST");
                Assert.Equal(1m, conn.Scalar($"select count(*) from {name}"));
                Assert.Equal(1086, Assert.Throws<SharpOraException>(() => tx.Rollback("not a plain name")).Number);
                conn.Execute($"insert into {name} values (4)");
                tx.Release("first");
                tx.Commit();
            }
            Assert.Equal("1,4", conn.Scalar($"select listagg(id, ',') within group (order by id) from {name}"));
        }
        finally
        {
            conn.Execute($"drop table {name} purge");
        }
    }
}

using System.Data;
using SharpOra.Internal;

namespace SharpOra.Tests;

public class BindMatchingTests
{
    private static SharpOraCommand Command(string sql, bool bindByName, params (string Name, object? Value)[] parameters)
    {
        var cmd = new SharpOraCommand(sql) { BindByName = bindByName };
        foreach (var (name, value) in parameters)
            cmd.Parameters.Add(name, value);
        return cmd;
    }

    private static object?[] ValuesPerBind(SharpOraCommand cmd, Statement stmt)
    {
        var values = new object?[stmt.Binds.Count];
        foreach (var (p, infos) in cmd.MatchParameters(stmt))
        {
            foreach (var info in infos)
                values[stmt.Binds.IndexOf(info)] = p.Value;
        }
        return values;
    }

    [Fact]
    public void By_name_fills_every_occurrence_and_ignores_extra_parameters()
    {
        var stmt = Statement.Prepare("select :a, :b, :a from dual");
        var cmd = Command(stmt.Sql, bindByName: true, ("b", 2), ("extra", 9), ("A", 1));
        Assert.Equal([1, 2, 1], ValuesPerBind(cmd, stmt));
    }

    [Fact]
    public void By_position_in_sql_each_occurrence_is_a_position()
    {
        var stmt = Statement.Prepare("select :a, :b, :a from dual");
        var cmd = Command(stmt.Sql, bindByName: false, ("x", 1), ("y", 2), ("z", 3));
        Assert.Equal([1, 2, 3], ValuesPerBind(cmd, stmt));
    }

    [Fact]
    public void By_position_ignores_parameter_names()
    {
        var stmt = Statement.Prepare("select :b, :a from dual");
        var cmd = Command(stmt.Sql, bindByName: false, ("a", 1), ("b", 2));
        Assert.Equal([1, 2], ValuesPerBind(cmd, stmt));
    }

    [Fact]
    public void By_position_in_plsql_a_repeated_name_is_one_position()
    {
        var stmt = Statement.Prepare("begin :x := :x + :y; end;");
        var cmd = Command(stmt.Sql, bindByName: false, ("p1", 1), ("p2", 2));
        Assert.Equal([1, 2], ValuesPerBind(cmd, stmt));
    }

    [Fact]
    public void By_position_count_mismatch_is_reported()
    {
        var stmt = Statement.Prepare("select :a, :b from dual");
        var tooFew = Assert.Throws<SharpOraException>(() => Command(stmt.Sql, false, ("x", 1)).MatchParameters(stmt));
        Assert.Equal(1008, tooFew.Number);
        var tooMany = Assert.Throws<SharpOraException>(() => Command(stmt.Sql, false, ("x", 1), ("y", 2), ("z", 3)).MatchParameters(stmt));
        Assert.Equal(1036, tooMany.Number);
    }

    [Fact]
    public void Stored_procedure_by_position_uses_numbered_placeholders()
    {
        var cmd = new SharpOraCommand("pkg.proc") { CommandType = CommandType.StoredProcedure, BindByName = false };
        cmd.Parameters.Add("same", 1);
        cmd.Parameters.Add("same", 2);
        cmd.Parameters.Add(new SharpOraParameter { Value = 3 });
        Assert.Equal("BEGIN pkg.proc(:1, :2, :3); END;", cmd.BuildSql());
    }

    [Fact]
    public void Stored_procedure_by_position_binds_the_return_value_first_wherever_it_is()
    {
        var cmd = new SharpOraCommand("f") { CommandType = CommandType.StoredProcedure, BindByName = false };
        cmd.Parameters.Add("a", 1);
        cmd.Parameters.Add(new SharpOraParameter("ret", SharpOraDbType.Int32) { Direction = ParameterDirection.ReturnValue, Value = 0 });
        cmd.Parameters.Add("b", 2);
        var sql = cmd.BuildSql();
        Assert.Equal("BEGIN :1 := f(:2, :3); END;", sql);

        var stmt = Statement.Prepare(sql);
        var matched = cmd.MatchParameters(stmt);
        Assert.Equal(["ret", "a", "b"], matched.Select(m => m.Parameter.ParameterName));
    }

    [Fact]
    public void Stored_procedure_by_name_binds_the_return_value_first_wherever_it_is()
    {
        var cmd = new SharpOraCommand("f") { CommandType = CommandType.StoredProcedure };
        cmd.Parameters.Add("p_a", 1);
        cmd.Parameters.Add(new SharpOraParameter("ret", SharpOraDbType.Int32) { Direction = ParameterDirection.ReturnValue });
        Assert.Equal("BEGIN :RET := f(P_A => :P_A); END;", cmd.BuildSql());
    }
}

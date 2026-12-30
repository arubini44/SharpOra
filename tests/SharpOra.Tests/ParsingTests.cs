using SharpOra.Internal;

namespace SharpOra.Tests;

public class ConnectDescriptorTests
{
    [Theory]
    [InlineData("dbhost/ORCL", "dbhost", 1521, "ORCL")]
    [InlineData("dbhost:1522/ORCL", "dbhost", 1522, "ORCL")]
    [InlineData("//dbhost:1522/svc.example.com", "dbhost", 1522, "svc.example.com")]
    [InlineData("tcp://10.0.0.1:1521/X", "10.0.0.1", 1521, "X")]
    [InlineData("[::1]:1600/FREEPDB1", "::1", 1600, "FREEPDB1")]
    public void EzConnect(string text, string host, int port, string service)
    {
        var d = ConnectDescriptor.Parse(text);
        Assert.Single(d.Addresses);
        Assert.Equal(host, d.Addresses[0].Host);
        Assert.Equal(port, d.Addresses[0].Port);
        Assert.Equal(service, d.ServiceName);
    }

    [Fact]
    public void EzConnect_server_type_and_instance()
    {
        var d = ConnectDescriptor.Parse("h:1521/svc:dedicated/inst1");
        Assert.Equal("svc", d.ServiceName);
        Assert.Equal("dedicated", d.ServerType);
        Assert.Equal("inst1", d.InstanceName);
    }

    [Fact]
    public void EzConnect_plus_parameters()
    {
        var d = ConnectDescriptor.Parse("h/svc?expire_time=5&connect_timeout=3");
        Assert.Equal(5, d.ExpireTime);
        Assert.Equal(TimeSpan.FromSeconds(3), d.TransportConnectTimeout);
    }

    [Fact]
    public void Full_descriptor()
    {
        var d = ConnectDescriptor.Parse(
            "(DESCRIPTION = (ADDRESS_LIST = (ADDRESS = (PROTOCOL = TCP)(HOST = h1)(PORT = 1521))(ADDRESS=(PROTOCOL=tcp)(HOST=h2)(PORT=1522)))" +
            "(CONNECT_DATA = (SERVER = DEDICATED)(SERVICE_NAME = orclpdb)))");
        Assert.Equal(2, d.Addresses.Count);
        Assert.Equal("h2", d.Addresses[1].Host);
        Assert.Equal(1522, d.Addresses[1].Port);
        Assert.Equal("orclpdb", d.ServiceName);
        Assert.Equal("dedicated", d.ServerType);
    }

    [Theory]
    [InlineData("(DESCRIPTION=(LOAD_BALANCE=ON)(ADDRESS=(PROTOCOL=TCP)(HOST=h)))", true)]
    [InlineData("(DESCRIPTION=(ADDRESS_LIST=(LOAD_BALANCE=yes)(ADDRESS=(PROTOCOL=TCP)(HOST=h))))", true)]
    [InlineData("(DESCRIPTION=(ADDRESS_LIST=(LOAD_BALANCE=off)(ADDRESS=(PROTOCOL=TCP)(HOST=h))))", false)]
    [InlineData("(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=h)))", false)]
    public void Load_balancing(string text, bool expected) => Assert.Equal(expected, ConnectDescriptor.Parse(text).LoadBalance);

    [Fact]
    public void Descriptor_with_sid()
    {
        var d = ConnectDescriptor.Parse("(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=h)(PORT=1521))(CONNECT_DATA=(SID=ORCL)))");
        Assert.Equal("ORCL", d.Sid);
        Assert.Null(d.ServiceName);
        var cs = d.BuildConnectString(d.Addresses[0], "prog", "machine", "user", "id");
        Assert.Contains("(SID=ORCL)", cs);
    }

    [Fact]
    public void Built_connect_string_matches_python_oracledb_layout()
    {
        var d = ConnectDescriptor.Parse("192.168.1.33:1521/ORCL");
        var cs = d.BuildConnectString(d.Addresses[0], "app", "pc", "me", "ABC=");
        Assert.Equal(
            "(DESCRIPTION=(ADDRESS=(PROTOCOL=tcp)(HOST=192.168.1.33)(PORT=1521))(CONNECT_DATA=(SERVICE_NAME=ORCL)(CID=(PROGRAM=app)(HOST=pc)(USER=me))(CONNECTION_ID=ABC=)))",
            cs);
    }

    [Theory]
    [InlineData("")]
    [InlineData("(DESCRIPTION=(CONNECT_DATA=(SERVICE_NAME=x)))")]
    [InlineData("(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=h)(PORT=abc)))")]
    [InlineData("(DESCRIPTION=(ADDRESS=(PROTOCOL=TCP)(HOST=h)")]
    [InlineData("h:99999/x")]
    public void Invalid_data_sources_are_rejected(string text)
    {
        Assert.ThrowsAny<ArgumentException>(() => ConnectDescriptor.Parse(text));
    }

    [Fact]
    public void Tcps_is_not_supported_yet()
    {
        Assert.Throws<NotSupportedException>(() => ConnectDescriptor.Parse("tcps://h:2484/x"));
    }
}

public class SqlParserTests
{
    private static Statement Parse(string sql) => Statement.Prepare(sql);

    [Fact]
    public void Finds_bind_names_in_order()
    {
        var s = Parse("select * from t where a = :a and b = :Bee and c = :a");
        Assert.True(s.IsQuery);
        Assert.Equal(["A", "BEE"], s.BindNames);
        Assert.Equal(3, s.Binds.Count); // SQL: every occurrence is a bind
    }

    [Fact]
    public void Plsql_repeated_names_are_one_bind()
    {
        var s = Parse("begin :x := :x + 1; :y := :x; end;");
        Assert.True(s.IsPlsql);
        Assert.Equal(2, s.Binds.Count);
    }

    [Fact]
    public void Ignores_strings_comments_and_quoted_identifiers()
    {
        var s = Parse("""
            select ':no1', q'[:no2]', "COL:NO3" -- :no4
            /* :no5 */ from dual where x = :yes
            """);
        Assert.Equal(["YES"], s.BindNames);
    }

    [Fact]
    public void Quoted_and_numeric_bind_names()
    {
        var s = Parse("insert into t values (:\"MixedCase\", :1, :2)");
        Assert.True(s.IsDml);
        Assert.Equal(["MixedCase", "1", "2"], s.BindNames);
    }

    [Fact]
    public void Json_colon_after_string_is_not_a_bind()
    {
        var s = Parse("select json_object('a' : 1) from dual");
        Assert.Empty(s.BindNames);
    }

    [Fact]
    public void Dml_returning_into()
    {
        var s = Parse("insert into t (a) values (:a) returning id into :id");
        Assert.True(s.IsReturning);
        Assert.False(s.Binds[0].IsReturnBind);
        Assert.True(s.Binds[1].IsReturnBind);
    }

    [Theory]
    [InlineData("create table x (a number)")]
    [InlineData("  ALTER session set nls_date_format = 'YYYY'")]
    [InlineData("truncate table x")]
    public void Ddl(string sql)
    {
        Assert.True(Parse(sql).IsDdl);
    }

    [Theory]
    [InlineData("with x as (select 1 from dual) select * from x")]
    [InlineData("  (select 1 from dual)")]
    [InlineData("select/*+ hint */ 1 from dual")]
    public void Queries(string sql)
    {
        Assert.True(Parse(sql).IsQuery);
    }

    [Fact]
    public void Missing_quote_is_reported()
    {
        Assert.Throws<ArgumentException>(() => Parse("select 'abc from dual"));
    }
}

public class ConnectionStringBuilderTests
{
    [Fact]
    public void Odp_keywords_and_aliases()
    {
        var b = new SharpOraConnectionStringBuilder("Data Source=h:1521/svc;User Id=scott;Password=tiger;Pooling=false;Min Pool Size=2;Max Pool Size=10;Connection Timeout=5");
        Assert.Equal("h:1521/svc", b.DataSource);
        Assert.Equal("scott", b.UserId);
        Assert.Equal("tiger", b.Password);
        Assert.False(b.Pooling);
        Assert.Equal(2, b.MinPoolSize);
        Assert.Equal(10, b.MaxPoolSize);
        Assert.Equal(5, b.ConnectionTimeout);
        var alias = new SharpOraConnectionStringBuilder("server=x/y;uid=u;pwd=p");
        Assert.Equal("x/y", alias.DataSource);
        Assert.Equal("u", alias.UserId);
        Assert.Equal("p", alias.Password);
    }

    [Fact]
    public void ToString_hides_the_password()
    {
        var b = new SharpOraConnectionStringBuilder("Data Source=h/s;User Id=u;Password=secret");
        Assert.DoesNotContain("secret", b.ToString());
    }

    [Fact]
    public void Unknown_keyword_throws()
    {
        Assert.Throws<ArgumentException>(() => new SharpOraConnectionStringBuilder("Foo=1"));
    }

    [Fact]
    public void Invalid_values_throw()
    {
        Assert.Throws<ArgumentException>(() => new SharpOraConnectionStringBuilder("Pooling=maybe"));
        Assert.Throws<ArgumentException>(() => new SharpOraConnectionStringBuilder("Max Pool Size=-1"));
        Assert.Throws<ArgumentException>(() => new SharpOraConnectionStringBuilder("DBA Privilege=ROOT"));
        Assert.Throws<ArgumentException>(() => new SharpOraConnectionStringBuilder("Self Tuning=maybe"));
    }

    [Fact]
    public void Keywords_that_only_tune_odp_net_are_accepted()
    {
        var b = new SharpOraConnectionStringBuilder("Data Source=h/s;Incr Pool Size=5;Decr Pool Size=1;Self Tuning=false;HA Events=false;Load Balancing=false;"
            + "Metadata Pooling=true;Statement Cache Purge=false;Pool Regulator=100;Application Continuity=true;Enlist=false");
        Assert.Equal("h/s", b.DataSource);
        b["Enlist"] = "dynamic";
        b["Enlist"] = false;
    }

    /// <summary>Statements that the application expects to be part of a distributed transaction would be committed on their own.</summary>
    [Fact]
    public void Distributed_transactions_are_refused()
    {
        var e = Assert.Throws<ArgumentException>(() => new SharpOraConnectionStringBuilder("Data Source=h/s;Enlist=true"));
        Assert.Contains("Enlist", e.Message);
    }

    [Theory]
    [InlineData("Tns Admin")]
    [InlineData("TNS_ADMIN")]
    [InlineData("TnsAdmin")]
    public void Tns_admin_keyword(string keyword) =>
        Assert.Equal("C:/oracle/admin", new SharpOraConnectionStringBuilder($"{keyword}=C:/oracle/admin").TnsAdmin);
}

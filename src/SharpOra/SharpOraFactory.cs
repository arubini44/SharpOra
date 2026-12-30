using System.Data.Common;

namespace SharpOra;

/// <summary>Creates SharpOra ADO.NET objects. Register it with <c>DbProviderFactories.RegisterFactory("SharpOra", SharpOraFactory.Instance)</c>.</summary>
public sealed class SharpOraFactory : DbProviderFactory
{
    /// <summary>The singleton instance.</summary>
    public static readonly SharpOraFactory Instance = new();

    private SharpOraFactory()
    {
    }

    /// <inheritdoc />
    public override bool CanCreateDataSourceEnumerator => false;

    /// <inheritdoc />
    public override bool CanCreateBatch => false;

    /// <inheritdoc />
    public override bool CanCreateCommandBuilder => false;

    /// <inheritdoc />
    public override bool CanCreateDataAdapter => true;

    /// <inheritdoc />
    public override DbCommand CreateCommand() => new SharpOraCommand();

    /// <inheritdoc />
    public override DbConnection CreateConnection() => new SharpOraConnection();

    /// <inheritdoc />
    public override DbConnectionStringBuilder CreateConnectionStringBuilder() => new SharpOraConnectionStringBuilder();

    /// <inheritdoc />
    public override DbDataAdapter CreateDataAdapter() => new SharpOraDataAdapter();

    /// <inheritdoc />
    public override DbParameter CreateParameter() => new SharpOraParameter();

    /// <inheritdoc />
    public override DbDataSource CreateDataSource(string connectionString) => new SharpOraDataSource(connectionString);
}

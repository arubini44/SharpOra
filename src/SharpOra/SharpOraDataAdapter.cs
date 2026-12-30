using System.Data.Common;

namespace SharpOra;

/// <summary>
/// Fills a <see cref="System.Data.DataTable"/> or a <see cref="System.Data.DataSet"/>
/// and writes the changes back with the given commands. There is no command
/// builder: the insert, update and delete commands are written by hand.
/// </summary>
public sealed class SharpOraDataAdapter : DbDataAdapter
{
    /// <summary>Creates an adapter without commands.</summary>
    public SharpOraDataAdapter()
    {
    }

    /// <summary>Creates an adapter for a query.</summary>
    /// <param name="selectCommand">The query.</param>
    public SharpOraDataAdapter(SharpOraCommand selectCommand)
    {
        SelectCommand = selectCommand;
    }

    /// <summary>Creates an adapter for a query.</summary>
    /// <param name="selectCommandText">The text of the query.</param>
    /// <param name="connection">The connection; when closed, it is opened for the time of the call.</param>
    public SharpOraDataAdapter(string selectCommandText, SharpOraConnection connection)
        : this(new SharpOraCommand(selectCommandText, connection))
    {
    }

    /// <summary>The query that returns the rows.</summary>
    public new SharpOraCommand? SelectCommand
    {
        get => (SharpOraCommand?)base.SelectCommand;
        set => base.SelectCommand = value;
    }

    /// <summary>The statement that inserts a new row.</summary>
    public new SharpOraCommand? InsertCommand
    {
        get => (SharpOraCommand?)base.InsertCommand;
        set => base.InsertCommand = value;
    }

    /// <summary>The statement that updates a changed row.</summary>
    public new SharpOraCommand? UpdateCommand
    {
        get => (SharpOraCommand?)base.UpdateCommand;
        set => base.UpdateCommand = value;
    }

    /// <summary>The statement that deletes a row.</summary>
    public new SharpOraCommand? DeleteCommand
    {
        get => (SharpOraCommand?)base.DeleteCommand;
        set => base.DeleteCommand = value;
    }
}

using System.Collections;
using System.Data;
using System.Data.Common;

namespace SharpOra;

/// <summary>The parameters of a <see cref="SharpOraCommand"/>.</summary>
public sealed class SharpOraParameterCollection : DbParameterCollection, IList<SharpOraParameter>
{
    private readonly List<SharpOraParameter> _items = [];

    internal SharpOraParameterCollection()
    {
    }

    /// <inheritdoc />
    public override int Count => _items.Count;

    /// <inheritdoc />
    public override object SyncRoot => ((ICollection)_items).SyncRoot;

    /// <inheritdoc />
    public override bool IsReadOnly => false;

    /// <inheritdoc />
    public override bool IsFixedSize => false;

    /// <inheritdoc />
    public override bool IsSynchronized => false;

    /// <summary>Gets or sets the parameter at the given index.</summary>
    public new SharpOraParameter this[int index]
    {
        get => _items[index];
        set => _items[index] = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>Gets or sets the parameter with the given name.</summary>
    public new SharpOraParameter this[string parameterName]
    {
        get => _items[IndexOfOrThrow(parameterName)];
        set => _items[IndexOfOrThrow(parameterName)] = value ?? throw new ArgumentNullException(nameof(value));
    }

    private int IndexOfOrThrow(string parameterName)
    {
        int index = IndexOf(parameterName);
        if (index < 0)
            throw new IndexOutOfRangeException($"Parameter '{parameterName}' not found in the collection.");
        return index;
    }

    /// <summary>Adds a parameter.</summary>
    public SharpOraParameter Add(SharpOraParameter parameter)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        _items.Add(parameter);
        return parameter;
    }

    /// <summary>Adds a parameter with a name and a value.</summary>
    public SharpOraParameter Add(string parameterName, object? value) => Add(new SharpOraParameter(parameterName, value));

    /// <summary>Adds a parameter with a name and an Oracle type.</summary>
    public SharpOraParameter Add(string parameterName, SharpOraDbType dbType) => Add(new SharpOraParameter(parameterName, dbType));

    /// <summary>Adds a parameter with a name, an Oracle type, a value and a direction.</summary>
    public SharpOraParameter Add(string parameterName, SharpOraDbType dbType, object? value, ParameterDirection direction) =>
        Add(new SharpOraParameter(parameterName, dbType, value, direction));

    /// <summary>Adds a parameter with a name and a value.</summary>
    public SharpOraParameter AddWithValue(string parameterName, object? value) => Add(parameterName, value);

    /// <inheritdoc />
    public override int Add(object value)
    {
        Add(Cast(value));
        return _items.Count - 1;
    }

    /// <inheritdoc />
    public override void AddRange(Array values)
    {
        ArgumentNullException.ThrowIfNull(values);
        foreach (var v in values)
            Add(Cast(v));
    }

    private static SharpOraParameter Cast(object? value) =>
        value as SharpOraParameter ?? throw new InvalidCastException($"Only SharpOraParameter objects can be added (got {value?.GetType().Name ?? "null"}).");

    /// <inheritdoc />
    public override void Clear() => _items.Clear();

    /// <inheritdoc />
    public override bool Contains(object value) => value is SharpOraParameter p && _items.Contains(p);

    /// <inheritdoc />
    public override bool Contains(string value) => IndexOf(value) >= 0;

    /// <inheritdoc />
    public override void CopyTo(Array array, int index) => ((ICollection)_items).CopyTo(array, index);

    /// <inheritdoc />
    public override IEnumerator GetEnumerator() => _items.GetEnumerator();

    IEnumerator<SharpOraParameter> IEnumerable<SharpOraParameter>.GetEnumerator() => _items.GetEnumerator();

    /// <inheritdoc />
    protected override DbParameter GetParameter(int index) => _items[index];

    /// <inheritdoc />
    protected override DbParameter GetParameter(string parameterName) => this[parameterName];

    /// <inheritdoc />
    public override int IndexOf(object value) => value is SharpOraParameter p ? _items.IndexOf(p) : -1;

    /// <inheritdoc />
    public override int IndexOf(string parameterName)
    {
        var probe = new SharpOraParameter { ParameterName = parameterName }.NormalizedName;
        for (int i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].ParameterName, parameterName, StringComparison.Ordinal))
                return i;
        }
        for (int i = 0; i < _items.Count; i++)
        {
            if (string.Equals(_items[i].NormalizedName, probe, StringComparison.Ordinal))
                return i;
        }
        return -1;
    }

    /// <inheritdoc />
    public override void Insert(int index, object value) => _items.Insert(index, Cast(value));

    /// <inheritdoc />
    public override void Remove(object value) => _items.Remove(Cast(value));

    /// <inheritdoc />
    public override void RemoveAt(int index) => _items.RemoveAt(index);

    /// <inheritdoc />
    public override void RemoveAt(string parameterName) => _items.RemoveAt(IndexOfOrThrow(parameterName));

    /// <inheritdoc />
    protected override void SetParameter(int index, DbParameter value) => _items[index] = Cast(value);

    /// <inheritdoc />
    protected override void SetParameter(string parameterName, DbParameter value) => _items[IndexOfOrThrow(parameterName)] = Cast(value);

    int IList<SharpOraParameter>.IndexOf(SharpOraParameter item) => _items.IndexOf(item);

    void IList<SharpOraParameter>.Insert(int index, SharpOraParameter item) => _items.Insert(index, item);

    void ICollection<SharpOraParameter>.Add(SharpOraParameter item) => Add(item);

    bool ICollection<SharpOraParameter>.Contains(SharpOraParameter item) => _items.Contains(item);

    void ICollection<SharpOraParameter>.CopyTo(SharpOraParameter[] array, int arrayIndex) => _items.CopyTo(array, arrayIndex);

    bool ICollection<SharpOraParameter>.Remove(SharpOraParameter item) => _items.Remove(item);

    internal List<SharpOraParameter> Items => _items;
}

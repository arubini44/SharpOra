using System.Text;

namespace SharpOra.FakeServer;

/// <summary>Oracle type numbers used by the fake server.</summary>
public static class FakeType
{
    public const byte Varchar = 1;
    public const byte Number = 2;
    public const byte Long = 8;
    public const byte Date = 12;
    public const byte Raw = 23;
    public const byte LongRaw = 24;
    public const byte Char = 96;
    public const byte BinaryDouble = 101;
    public const byte Cursor = 102;
    public const byte Object = 109;
    public const byte Clob = 112;
    public const byte Blob = 113;
    public const byte Json = 119;
    public const byte Timestamp = 180;
}

/// <summary>A column of a fake query.</summary>
public sealed record FakeColumn(string Name, byte Type, int Size = 4000, sbyte Precision = 0, sbyte Scale = 0)
{
    public bool IsLob => Type is FakeType.Clob or FakeType.Blob;

    public bool IsDefineOnly => IsLob || Type == FakeType.Json;
}

/// <summary>A LOB stored by the fake server. CLOB data is kept as text.</summary>
public sealed class FakeLob
{
    private readonly MemoryStream _bytes = new();
    private readonly StringBuilder _text = new();

    /// <summary>How many times an abstract LOB has been sent and not freed yet.</summary>
    internal int References;

    public byte Type { get; init; }
    /// <summary>A temporary LOB, which exists until the client frees it.</summary>
    public bool Temporary { get; init; }

    /// <summary>
    /// A temporary LOB that is the value of an expression. A real server (seen
    /// with 26ai) can send the same one in several cells and keeps it until it
    /// has been freed as many times as it has been sent.
    /// </summary>
    public bool Abstract { get; init; }

    public byte[] Bytes
    {
        get => _bytes.ToArray();
        init => _bytes.Write(value);
    }

    public string Text
    {
        get => _text.ToString();
        init => _text.Append(value);
    }

    public long Size => Type == FakeType.Clob ? _text.Length : _bytes.Length;

    internal ReadOnlySpan<byte> Slice(int offset, int count) => _bytes.GetBuffer().AsSpan(offset, count);

    internal string TextSlice(int offset, int count) => _text.ToString(offset, count);

    internal void Append(byte[] data) => _bytes.Write(data);

    internal void Append(string text) => _text.Append(text);
}

/// <summary>A query: columns and rows (byte[] wire values, <see cref="FakeLob"/>, a <see cref="FakeQuery"/> for a nested cursor, or null).</summary>
public sealed class FakeQuery
{
    public required IReadOnlyList<FakeColumn> Columns { get; init; }
    public required int RowCount { get; init; }

    /// <summary>Returns the values of a row.</summary>
    public required Func<int, object?[]> Row { get; init; }

    /// <summary>When set, rows repeat with this period and serialized responses are cached (benchmarks).</summary>
    public int CachePeriod { get; init; }

    /// <summary>Send repeated column values as a bit vector, like a real server does.</summary>
    public bool CompressDuplicates { get; init; }

    /// <summary>When positive, fetching this row fails with ORA-01476.</summary>
    public int FailAtRow { get; init; }

    internal Dictionary<(int Start, int Count, int Cursor), byte[]> Cache { get; } = [];

    public static FakeQuery Create(IReadOnlyList<FakeColumn> columns, params object?[][] rows) =>
        new() { Columns = columns, RowCount = rows.Length, Row = i => rows[i] };
}

/// <summary>An execute request as decoded by the server.</summary>
public sealed class FakeExecution
{
    public required string Sql { get; init; }
    public required int FunctionCode { get; init; }
    public required uint Options { get; init; }
    public required int Iterations { get; init; }
    public required bool Commit { get; init; }
    public required IReadOnlyList<FakeBind> Binds { get; init; }

    /// <summary>One entry per iteration; values in placeholder order.</summary>
    public required IReadOnlyList<object?[]> Rows { get; init; }
}

/// <summary>Bind metadata sent by the client.</summary>
public sealed record FakeBind(byte Type, int BufferSize, byte CharsetForm);

/// <summary>What the server answers to a statement that is not a registered query.</summary>
public sealed class FakeResult
{
    public long RowCount { get; init; }
    public int Error { get; init; }
    public string? ErrorMessage { get; init; }
    public int ErrorPosition { get; init; }
    public bool TransactionOpen { get; init; }

    /// <summary>
    /// Values of the output binds: placeholder index, value (wire bytes, a
    /// <see cref="FakeLob"/> or a <see cref="FakeQuery"/> for a REF CURSOR), and
    /// the "actual size" indicator (non-zero = truncated).
    /// </summary>
    public IReadOnlyList<(int Index, object? Value, int ActualSize)> Out { get; init; } = [];

    public IReadOnlyList<FakeQuery> ImplicitResults { get; init; } = [];

    /// <summary>Do not answer until the client sends a break, then answer ORA-01013.</summary>
    public bool WaitForBreak { get; init; }

    /// <summary>Extra bytes appended to a returned-parameters section, to make the response span several packets.</summary>
    public int Padding { get; init; }
}

/// <summary>Encodes CLR values as Oracle wire values (simple, slow and independent of the driver).</summary>
public static class Wire
{
    public static byte[] Text(string value) => Encoding.UTF8.GetBytes(value);

    public static byte[] Number(long value)
    {
        if (value == 0)
            return [0x80];
        bool negative = value < 0;
        var digits = new List<int>();
        var rest = System.Numerics.BigInteger.Abs(value);
        while (rest > 0)
        {
            digits.Insert(0, (int)(rest % 100));
            rest /= 100;
        }
        int exponent = digits.Count - 1;
        while (digits[^1] == 0)
            digits.RemoveAt(digits.Count - 1);
        var result = new List<byte> { (byte)(negative ? ~(193 + exponent) : 193 + exponent) };
        foreach (int d in digits)
            result.Add((byte)(negative ? 101 - d : d + 1));
        if (negative)
            result.Add(102);
        return result.ToArray();
    }

    /// <summary>A number with two decimals, given in hundredths.</summary>
    public static byte[] Hundredths(long value)
    {
        var bytes = Number(value);
        if (value != 0)
            bytes[0] += (byte)(value < 0 ? 1 : -1);
        return bytes;
    }

    public static byte[] Date(DateTime d) =>
        [(byte)(d.Year / 100 + 100), (byte)(d.Year % 100 + 100), (byte)d.Month, (byte)d.Day, (byte)(d.Hour + 1), (byte)(d.Minute + 1), (byte)(d.Second + 1)];
}

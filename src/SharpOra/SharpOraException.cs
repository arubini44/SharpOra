using System.Data.Common;

namespace SharpOra;

/// <summary>
/// An error returned by Oracle Database (ORA-nnnnn) or detected by the driver
/// while talking to it.
/// </summary>
public sealed class SharpOraException : DbException
{
    // Driver-side errors use negative numbers so they never collide with ORA- codes.
    internal const int ErrorProtocol = -1;
    internal const int ErrorConnectionClosed = -2;
    internal const int ErrorConnectionFailed = -3;
    internal const int ErrorListenerRefused = -4;
    internal const int ErrorUnsupportedVerifier = -5;
    internal const int ErrorServerVersion = -6;
    internal const int ErrorNotSupported = -7;
    internal const int ErrorInvalidServerResponse = -8;
    internal const int ErrorCallTimeout = -9;

    // ORA- codes that mean the session is gone
    private static readonly HashSet<int> SessionDeadCodes =
    [
        28, 31, 376, 603, 1012, 1033, 1034, 1089, 1090, 1092, 2396, 3113, 3114, 3122, 3135,
        12153, 12537, 12547, 12570, 12583, 27146, 28511,
    ];

    /// <summary>Creates an exception with a message.</summary>
    public SharpOraException(string message)
        : base(message)
    {
    }

    /// <summary>Creates an exception with a message and an inner exception.</summary>
    public SharpOraException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    internal SharpOraException(string message, int number, Exception? innerException = null, int offset = 0)
        : base(message, innerException)
    {
        Number = number;
        Offset = offset;
    }

    /// <summary>
    /// The Oracle error code (for example 942 for ORA-00942). Errors detected by
    /// the driver itself (protocol errors, lost connections, ...) have a
    /// negative number.
    /// </summary>
    public int Number { get; }

    /// <inheritdoc />
    public override int ErrorCode => Number;

    /// <summary>
    /// The character position in the SQL text where the error was detected (or
    /// the row number for errors raised while processing rows), when the server
    /// provides it; otherwise 0.
    /// </summary>
    public int Offset { get; }

    /// <summary>True when the error means the session or connection is no longer usable.</summary>
    public bool IsSessionDead => Number is ErrorConnectionClosed or ErrorCallTimeout || SessionDeadCodes.Contains(Number);

    /// <inheritdoc />
    public override bool IsTransient => IsSessionDead || Number == ErrorConnectionFailed
                                         || Number is 60 or 4068 or 4061 or 8177 or 12514 or 12516 or 12519 or 12520 or 12521 or 12528;

    /// <summary>Creates an exception from an error message returned by the server ("ORA-nnnnn: text").</summary>
    internal static SharpOraException FromServer(int number, string? message, int offset)
    {
        message ??= $"ORA-{number:D5}";
        return new SharpOraException(message, number, null, offset);
    }
}

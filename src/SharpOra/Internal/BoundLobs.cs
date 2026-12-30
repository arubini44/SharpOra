using SharpOra.Internal.Protocol;

namespace SharpOra.Internal;

/// <summary>
/// The temporary LOBs created for the parameters of one command. A query (or a
/// REF CURSOR opened by the command) can still need them after the execution:
/// later rows depend on them, and a column can be one of them, sent back with
/// the same locator. They are freed when the command and all the cursors that
/// may use them are done.
/// </summary>
internal sealed class BoundLobs(OracleSession session)
{
    private readonly List<LobLocator> _lobs = [];
    private int _users = 1; // the command

    public void Add(LobLocator lob) => _lobs.Add(lob);

    /// <summary>True if the locator is the one of a parameter: it must not be freed separately.</summary>
    public bool Contains(LobLocator lob)
    {
        foreach (var own in _lobs)
        {
            if (LobIdentity.Instance.Equals(own, lob))
                return true;
        }
        return false;
    }

    public void AddUser() => _users++;

    public void RemoveUser()
    {
        if (--_users > 0)
            return;
        foreach (var lob in _lobs)
            LobOperations.FreeTemp(session, lob);
    }
}

/// <summary>Locators are equal when they refer to the same LOB: the flags in them can differ.</summary>
internal sealed class LobIdentity : IEqualityComparer<LobLocator>
{
    public static readonly LobIdentity Instance = new();

    private const int FlagsStart = TnsConst.LobLocOffsetFlag1;
    private const int FlagsEnd = TnsConst.LobLocOffsetFlag4 + 1;

    public bool Equals(LobLocator? x, LobLocator? y)
    {
        if (ReferenceEquals(x, y))
            return true;
        if (x is null || y is null)
            return false;
        ReadOnlySpan<byte> a = x.Locator, b = y.Locator;
        if (a.Length != b.Length || a.Length <= FlagsEnd)
            return a.SequenceEqual(b);
        return a[..FlagsStart].SequenceEqual(b[..FlagsStart]) && a[FlagsEnd..].SequenceEqual(b[FlagsEnd..]);
    }

    public int GetHashCode(LobLocator lob)
    {
        var hash = new HashCode();
        if (lob.Locator.Length > FlagsEnd)
            hash.AddBytes(lob.Locator.AsSpan(FlagsEnd));
        return hash.ToHashCode();
    }
}

// Ported from python-oracledb 26.3.0b1 (commit 78fd1cb)
//   src/oracledb/impl/thin/statement.pyx (StatementParser, Statement, BindInfo)
//   src/oracledb/impl/thin/statement_cache.pyx
//   src/oracledb/impl/base/parsers.pyx (parse_quoted_string)
// Copyright (c) 2020, 2026, Oracle and/or its affiliates. Dual-licensed under
// Apache-2.0 / UPL-1.0; see THIRD-PARTY-NOTICES.md.

using System.Text;

namespace SharpOra.Internal;

/// <summary>A bind placeholder found in the SQL text.</summary>
internal sealed class BindInfo(string name, bool isReturnBind)
{
    public string Name { get; } = name;
    public bool IsReturnBind { get; } = isReturnBind;

    /// <summary>Direction reported by the server for PL/SQL binds (IO vector).</summary>
    public byte BindDir;

    // metadata of the last variable bound (to detect changes that need a full execute)
    public byte OraType;
    public byte CsForm;
    public uint BufferSize;
    public uint MaxSize;
    public bool IsLong;
    public bool HasMetadata;

    public BindVar? Var;

    public BindInfo Copy() => new(Name, IsReturnBind);
}

/// <summary>
/// A SQL statement prepared on the server (cursor id) with its bind
/// placeholders and fetch metadata.
/// </summary>
internal sealed class Statement
{
    public string Sql = "";
    public byte[] SqlBytes = [];
    public ushort CursorId;
    public bool IsQuery;
    public bool IsPlsql;
    public bool IsDml;
    public bool IsDdl;
    public bool IsReturning;

    /// <summary>A query that probably has a FOR UPDATE clause (it contains the word UPDATE).</summary>
    public bool IsForUpdate;
    public List<BindInfo> Binds = [];
    public Dictionary<string, List<BindInfo>> BindsByName = new(StringComparer.Ordinal);

    /// <summary>Bind names in order of first appearance.</summary>
    public List<string> BindNames = [];

    public ColumnMetadata[]? FetchMetadata;
    public FetchVar[]? FetchVars;

    /// <summary>The search by name for <see cref="FetchVars"/>, once a reader has needed it.</summary>
    public ColumnNames? ColumnNames;
    public bool Executed;
    public bool BindsChanged;
    public bool HasInOutBinds;
    public bool NoPrefetch;
    public bool RequiresDefine;
    public bool ReturnToCache;
    public bool InUse;
    public bool IsNested;

    public static Statement Prepare(string sql)
    {
        var stmt = new Statement
        {
            Sql = sql,
            SqlBytes = Encoding.UTF8.GetBytes(sql),
        };
        new SqlParser(sql).Parse(stmt);
        return stmt;
    }

    public Statement Copy()
    {
        var copy = new Statement
        {
            Sql = Sql,
            SqlBytes = SqlBytes,
            IsQuery = IsQuery,
            IsPlsql = IsPlsql,
            IsDml = IsDml,
            IsDdl = IsDdl,
            IsReturning = IsReturning,
            IsForUpdate = IsForUpdate,
        };
        foreach (var b in Binds)
            copy.Register(b.Copy());
        return copy;
    }

    internal void AddBind(string name)
    {
        // in PL/SQL a name used several times is a single bind
        if (IsPlsql && BindsByName.ContainsKey(name))
            return;
        if (IsReturning && BindsByName.TryGetValue(name, out var existing) && !existing[^1].IsReturnBind)
            throw new SharpOraException($"The bind variable :{name} is used both as an input and as a RETURNING INTO bind, which is not supported.", SharpOraException.ErrorNotSupported);
        Register(new BindInfo(name, IsReturning));
    }

    private void Register(BindInfo info)
    {
        Binds.Add(info);
        if (BindsByName.TryGetValue(info.Name, out var list))
        {
            list.Add(info);
        }
        else
        {
            BindsByName[info.Name] = [info];
            BindNames.Add(info.Name);
        }
    }

    internal void DetermineStatementType(string keyword)
    {
        switch (keyword)
        {
            case "DECLARE":
            case "BEGIN":
            case "CALL":
                IsPlsql = true;
                break;
            case "SELECT":
            case "WITH":
                IsQuery = true;
                break;
            case "INSERT":
            case "UPDATE":
            case "DELETE":
            case "MERGE":
                IsDml = true;
                break;
            case "CREATE":
            case "ALTER":
            case "DROP":
            case "GRANT":
            case "REVOKE":
            case "ANALYZE":
            case "AUDIT":
            case "COMMENT":
            case "TRUNCATE":
                IsDdl = true;
                break;
        }
    }

    /// <summary>Forgets the server cursor: the statement will be parsed again on next execute.</summary>
    public void ResetCursorState()
    {
        CursorId = 0;
        FetchVars = null;
        FetchMetadata = null;
        Executed = false;
        RequiresDefine = false;
        NoPrefetch = false;
    }
}

/// <summary>Finds the statement type and the bind variable names in SQL text.</summary>
internal sealed class SqlParser(string sql)
{
    private readonly string _sql = sql;
    private int _pos;
    private int _tempPos;
    private bool _returningKeywordFound;

    public void Parse(Statement stmt)
    {
        bool initialKeywordFound = false, lastWasString = false, lastWasAlpha = false;
        char lastCh = '\0', alphaStartCh = '\0';
        int alphaStartPos = 0;
        int numChars = _sql.Length;

        while (_pos < numChars)
        {
            _tempPos = _pos;
            char ch = _sql[_pos];

            bool isAlpha = char.IsLetter(ch);
            if (isAlpha && !lastWasAlpha)
            {
                alphaStartPos = _pos;
                alphaStartCh = ch;
            }
            else if (!isAlpha && lastWasAlpha)
            {
                int alphaLen = _pos - alphaStartPos;
                if (!initialKeywordFound)
                {
                    var keyword = _sql[alphaStartPos.._pos].ToUpperInvariant();
                    stmt.DetermineStatementType(keyword);
                    if (stmt.IsDdl)
                        break;
                    initialKeywordFound = true;
                }
                else if (stmt.IsDml && !_returningKeywordFound && alphaLen == 9 && (alphaStartCh is 'r' or 'R'))
                {
                    if (_sql.AsSpan(alphaStartPos, 9).Equals("RETURNING", StringComparison.OrdinalIgnoreCase))
                        _returningKeywordFound = true;
                }
                else if (stmt.IsQuery && alphaLen == 6 && (alphaStartCh is 'u' or 'U'))
                {
                    MarkForUpdate(stmt, alphaStartPos);
                }
                else if (_returningKeywordFound && alphaLen == 4 && (alphaStartCh is 'i' or 'I'))
                {
                    if (_sql.AsSpan(alphaStartPos, 4).Equals("INTO", StringComparison.OrdinalIgnoreCase))
                        stmt.IsReturning = true;
                }
            }

            // a colon right after a string literal is JSON syntax, not a bind
            if (ch == '\'')
            {
                lastWasString = true;
                if (lastCh is 'q' or 'Q')
                {
                    ParseQString();
                }
                else
                {
                    _tempPos++;
                    ParseQuotedString(ch);
                    _pos--;
                }
            }
            else if (!char.IsWhiteSpace(ch))
            {
                if (ch == '-')
                {
                    ParseSingleLineComment();
                }
                else if (ch == '/')
                {
                    ParseMultipleLineComment();
                }
                else if (ch == '"')
                {
                    _tempPos++;
                    ParseQuotedString(ch);
                    _pos--;
                }
                else if (ch == ':' && !lastWasString)
                {
                    ParseBindName(stmt);
                }
                lastWasString = false;
            }

            _pos++;
            lastWasAlpha = isAlpha;
            lastCh = ch;
        }

        if (stmt.IsQuery && lastWasAlpha && numChars - alphaStartPos == 6)
            MarkForUpdate(stmt, alphaStartPos); // "... FOR UPDATE" at the very end

        // a statement made only of a keyword (e.g. "COMMIT") never sees a
        // non-alpha character after it
        if (!initialKeywordFound && lastWasAlpha && !stmt.IsDdl)
            stmt.DetermineStatementType(_sql[alphaStartPos..].ToUpperInvariant());
    }

    private void MarkForUpdate(Statement stmt, int pos)
    {
        if (_sql.AsSpan(pos, 6).Equals("UPDATE", StringComparison.OrdinalIgnoreCase))
            stmt.IsForUpdate = true;
    }

    private void ParseQuotedString(char quote)
    {
        while (_tempPos < _sql.Length)
        {
            char ch = _sql[_tempPos++];
            if (ch == quote)
            {
                _pos = _tempPos;
                return;
            }
        }
        throw new ArgumentException(quote == '\''
            ? "The SQL text is missing an ending single quote."
            : "The SQL text is missing an ending double quote.");
    }

    private void ParseQString()
    {
        bool exiting = false, inQString = false;
        char sep = '\0';
        _tempPos++;
        while (_tempPos < _sql.Length)
        {
            char ch = _sql[_tempPos];
            if (!inQString)
            {
                sep = ch switch
                {
                    '[' => ']',
                    '{' => '}',
                    '<' => '>',
                    '(' => ')',
                    _ => ch,
                };
                inQString = true;
            }
            else if (!exiting && ch == sep)
            {
                exiting = true;
            }
            else if (exiting)
            {
                if (ch == '\'')
                {
                    _pos = _tempPos;
                    return;
                }
                if (ch != sep)
                    exiting = false;
            }
            _tempPos++;
        }
        throw new ArgumentException("The SQL text is missing an ending single quote.");
    }

    private void ParseSingleLineComment()
    {
        bool inComment = false;
        _tempPos = _pos + 1;
        while (_tempPos < _sql.Length)
        {
            char ch = _sql[_tempPos];
            if (!inComment)
            {
                if (ch != '-')
                    return;
                inComment = true;
            }
            else if (IsLineBreak(ch))
            {
                break;
            }
            _tempPos++;
        }
        _pos = _tempPos;
    }

    /// <summary>Same set as Py_UNICODE_ISLINEBREAK (used by the reference parser).</summary>
    private static bool IsLineBreak(char ch) =>
        ch is (char)0x0A or (char)0x0B or (char)0x0C or (char)0x0D or (char)0x1C or (char)0x1D or (char)0x1E
            or (char)0x85 or (char)0x2028 or (char)0x2029;

    private void ParseMultipleLineComment()
    {
        bool inComment = false, exiting = false;
        _tempPos = _pos + 1;
        while (_tempPos < _sql.Length)
        {
            char ch = _sql[_tempPos];
            if (!inComment)
            {
                if (ch != '*')
                    break;
                inComment = true;
            }
            else if (ch == '*')
            {
                exiting = true;
            }
            else if (exiting)
            {
                if (ch == '/')
                {
                    _pos = _tempPos;
                    break;
                }
                exiting = false;
            }
            _tempPos++;
        }
    }

    private void ParseBindName(Statement stmt)
    {
        bool quoted = false, inBind = false, digitsOnly = false;
        int startPos = 0;
        _tempPos = _pos + 1;
        while (_tempPos < _sql.Length)
        {
            char ch = _sql[_tempPos];
            if (!inBind)
            {
                if (char.IsWhiteSpace(ch))
                {
                    _tempPos++;
                    continue;
                }
                if (ch == '"')
                    quoted = true;
                else if (char.IsDigit(ch))
                    digitsOnly = true;
                else if (!char.IsLetter(ch))
                    break;
                inBind = true;
                startPos = _tempPos;
            }
            else if (digitsOnly && !char.IsDigit(ch))
            {
                _pos = _tempPos - 1;
                break;
            }
            else if (quoted && ch == '"')
            {
                _pos = _tempPos;
                break;
            }
            else if (!digitsOnly && !quoted && !char.IsLetterOrDigit(ch) && ch is not ('_' or '$' or '#'))
            {
                _pos = _tempPos - 1;
                break;
            }
            _tempPos++;
        }
        if (inBind)
        {
            string name;
            if (quoted)
                name = _sql[(startPos + 1).._tempPos];
            else if (digitsOnly)
                name = _sql[startPos.._tempPos];
            else
                name = _sql[startPos.._tempPos].ToUpperInvariant();
            stmt.AddBind(name);
        }
    }
}

/// <summary>
/// Per-session LRU cache of statements keyed by SQL text, so that cursors
/// (and their parse) are reused across commands.
/// </summary>
internal sealed class StatementCache
{
    private readonly Dictionary<string, LinkedListNode<Statement>> _map = new(StringComparer.Ordinal);
    private readonly LinkedList<Statement> _lru = new();

    // a reader may be closed while another thread uses the session
    private readonly Lock _lock = new();

    /// <summary>Maximum number of cached statements; lowering it evicts the least recently used ones.</summary>
    public int MaxSize { get; private set; } = 20;

    public void SetMaxSize(int value, OracleSession session)
    {
        lock (_lock)
        {
            MaxSize = Math.Max(0, value);
            EvictOverflow(session);
        }
    }

    public Statement Get(string sql, OracleSession session)
    {
        lock (_lock)
        {
            if (_map.TryGetValue(sql, out var node))
            {
                var cached = node.Value;
                _lru.Remove(node);
                _lru.AddLast(node);
                // the same text is still being read by another reader: it needs its own cursor
                var available = cached.InUse ? cached.Copy() : cached;
                available.InUse = true;
                return available;
            }

            var stmt = Statement.Prepare(sql);
            stmt.InUse = true;
            if (!stmt.IsDdl && MaxSize > 0)
            {
                stmt.ReturnToCache = true;
                _map[sql] = _lru.AddLast(stmt);
                EvictOverflow(session);
            }
            return stmt;
        }
    }

    private void EvictOverflow(OracleSession session)
    {
        while (_map.Count > MaxSize)
        {
            var oldest = _lru.First!.Value;
            _lru.RemoveFirst();
            _map.Remove(oldest.Sql);
            // a statement still in use closes its cursor when it is returned
            if (oldest.InUse)
                oldest.ReturnToCache = false;
            else
                session.AddCursorToClose(oldest.CursorId);
        }
    }

    public void Return(Statement stmt, OracleSession session)
    {
        lock (_lock)
        {
            foreach (var b in stmt.Binds)
                b.Var = null;
            stmt.InUse = false;
            if (stmt.ReturnToCache || stmt.IsNested)
                return;
            if (stmt.CursorId != 0 && _map.TryGetValue(stmt.Sql, out var node) && node.Value.InUse)
            {
                // A copy made because the cached statement is still being read:
                // it takes its place, so that the next execution finds a cursor
                // to use again (a query repeated for each row of itself, as when
                // walking a tree). The other one is closed when it is returned.
                node.Value.ReturnToCache = false;
                node.Value = stmt;
                stmt.ReturnToCache = true;
                return;
            }
            session.AddCursorToClose(stmt.CursorId);
        }
    }

    /// <summary>Closes the cursor on the server but keeps the statement (it will be parsed again).</summary>
    public static void ClearCursor(Statement stmt, OracleSession session)
    {
        session.AddCursorToClose(stmt.CursorId);
        stmt.ResetCursorState();
    }
}

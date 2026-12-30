using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SharpOra.FakeServer;

/// <summary>
/// An in-process server that speaks enough TNS/TTC to log in and run scripted
/// statements over a real socket. It lets the whole driver be tested and
/// measured without a database. It is NOT a reference for the protocol: the
/// layouts mirror what python-oracledb reads and writes, and only tests against
/// a real database prove compatibility.
/// </summary>
public sealed class FakeOracleServer : IDisposable
{
    public const string User = "scott";
    public const string Password = "tiger";

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly ConcurrentDictionary<string, FakeQuery> _queries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Func<FakeExecution, FakeResult>> _statements = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<Socket, byte> _clients = new();
    private volatile bool _disposed;

    public FakeOracleServer(int fieldVersion = 7, int sdu = 8192, int maxStringSize = 4000, int port = 0)
    {
        FieldVersion = fieldVersion;
        Sdu = sdu;
        MaxStringSize = maxStringSize;
        if (port != 0)
            _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        new Thread(AcceptLoop) { IsBackground = true, Name = "fake-oracle-accept" }.Start();
    }

    /// <summary>TTC field version: 7 = 12.1, 24 = 23.4.</summary>
    public int FieldVersion { get; }
    public int Sdu { get; }
    public int MaxStringSize { get; }

    /// <summary>End every response with an explicit marker, as Oracle Database 23ai does.</summary>
    public bool EndOfResponse { get; set; }

    /// <summary>Characters or bytes of a LOB sent with its row.</summary>
    public int LobPrefetch { get; set; } = 65536;

    /// <summary>Time to wait before every response, to simulate a network.</summary>
    public TimeSpan Latency { get; set; }

    /// <summary>LOB reads wait for a break instead of answering.</summary>
    public bool HangLobReads { get; set; }

    /// <summary>When true the server accepts the connection and then never answers.</summary>
    public bool HangDuringLogon { get; set; }

    /// <summary>When positive, responses are sent in pieces of this size, each in its own TCP segment.</summary>
    public int SendPieceSize { get; set; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public string ConnectionString => $"Data Source=127.0.0.1:{Port}/FAKE;User Id={User};Password={Password}";

    /// <summary>Requests received after logon, e.g. "execute", "fetch 100", "commit".</summary>
    public ConcurrentQueue<string> Log { get; } = new();

    /// <summary>The define request of a returned cursor also returns its first rows.</summary>
    public bool FetchOnDefine { get; set; }

    /// <summary>Number of rows asked by each request that fetches.</summary>
    public ConcurrentQueue<int> FetchSizes { get; } = new();

    /// <summary>Protocol violations and unexpected failures; tests assert that it is empty.</summary>
    public ConcurrentQueue<string> Errors { get; } = new();

    /// <summary>Number of logons.</summary>
    public int Logons;

    /// <summary>Server cursors closed by the client.</summary>
    public ConcurrentQueue<int> ClosedCursors { get; } = new();

    /// <summary>Number of temporary LOBs that the client has received or created and not freed.</summary>
    public int TemporaryLobs => Lobs.Values.Count(lob => lob.Temporary || lob.Abstract);

    /// <summary>The last temporary LOB created by the client, e.g. for a parameter.</summary>
    public FakeLob? LastCreatedLob { get; internal set; }

    internal ConcurrentDictionary<int, FakeLob> Lobs { get; } = new();
    private int _nextLob;

    public void Query(string sql, FakeQuery query) => _queries[sql] = query;

    public void Statement(string sql, Func<FakeExecution, FakeResult> handler) => _statements[sql] = handler;

    internal bool TryGetQuery(string sql, out FakeQuery? query) => _queries.TryGetValue(sql, out query);

    internal Func<FakeExecution, FakeResult>? GetStatement(string sql) => _statements.GetValueOrDefault(sql);

    internal int Register(FakeLob lob)
    {
        foreach (var (id, existing) in Lobs)
        {
            if (ReferenceEquals(existing, lob))
                return id;
        }
        int next = Interlocked.Increment(ref _nextLob);
        Lobs[next] = lob;
        return next;
    }

    /// <summary>Drops every client connection, as a server restart or a firewall would.</summary>
    public void DropClients()
    {
        foreach (var socket in _clients.Keys)
        {
            try
            {
                socket.Shutdown(SocketShutdown.Both);
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) // just closed by its own thread
            {
            }
            socket.Dispose();
        }
    }

    private void AcceptLoop()
    {
        while (!_disposed)
        {
            Socket socket;
            try
            {
                socket = _listener.AcceptSocket();
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }
            socket.NoDelay = true;
            _clients[socket] = 0;
            new Thread(() => Serve(socket)) { IsBackground = true, Name = "fake-oracle-client" }.Start();
        }
    }

    private void Serve(Socket socket)
    {
        try
        {
            new FakeConnection(this, socket).Run();
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // the client went away
        }
        catch (Exception e)
        {
            Errors.Enqueue(e.ToString());
        }
        finally
        {
            _clients.TryRemove(socket, out _);
            socket.Dispose();
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _listener.Dispose();
        DropClients();
    }

    // ------------------------------------------------------------------
    // server side of O5LOGON with an 11G verifier
    // ------------------------------------------------------------------

    internal static readonly byte[] VerifierData = Convert.FromHexString("1F262D343B424950575E656C737A8188");

    internal static byte[] PasswordKey()
    {
#pragma warning disable CA5350 // the 11G verifier is defined with SHA-1
        return [.. SHA1.HashData([.. Encoding.UTF8.GetBytes(Password), .. VerifierData]), 0, 0, 0, 0];
#pragma warning restore CA5350
    }

    internal static byte[] Encrypt(byte[] key, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.EncryptCbc(data, new byte[16], PaddingMode.None);
    }

    internal static byte[] Decrypt(byte[] key, byte[] data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(data, new byte[16], PaddingMode.None);
    }

    internal static byte[] ComboKey(byte[] serverPart, byte[] clientPart)
    {
        var b = new byte[24];
        for (int i = 0; i < 24; i++)
            b[i] = (byte)(serverPart[i + 16] ^ clientPart[i + 16]);
#pragma warning disable CA5351 // mandated by the protocol
        byte[] key = [.. MD5.HashData(b.AsSpan(0, 16)), .. MD5.HashData(b.AsSpan(16))];
#pragma warning restore CA5351
        return key[..24];
    }
}

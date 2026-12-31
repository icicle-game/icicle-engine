using System.Runtime.InteropServices;
using System.Runtime.InteropServices.JavaScript;
using System.Runtime.Versioning;
using Icicle.Core;

namespace Icicle.Host.Browser;

/// <summary>A connection over the WebSocket that the browser has.</summary>
[SupportedOSPlatform("browser")]
public sealed partial class BrowserConnection : IHostConnection
{
    private const string ModuleName = "icicle-net";
    private readonly int _id;
    private bool _isClosed;

    internal BrowserConnection(Uri address) => _id = Open(address.AbsoluteUri);

    /// <summary>Imports <c>icicle-net.js</c>, which lies beside the bridge, once before the first connection.</summary>
    public static Task LoadAsync(string bridgeUrl) => JSHost.ImportAsync(ModuleName, new Uri(new Uri(bridgeUrl), "icicle-net.js").AbsoluteUri);

    public ConnectionState State => _isClosed ? ConnectionState.Closed : (ConnectionState)GetState(_id);

    public string? Problem => _isClosed ? null : GetProblem(_id);

    public void Send(ReadOnlySpan<byte> message)
    {
        if (_isClosed) return;
        // The other side only reads it.
        Send(_id, MemoryMarshal.CreateSpan(ref MemoryMarshal.GetReference(message), message.Length));
    }

    public bool TryReceive(out ReadOnlyMemory<byte> message)
    {
        var bytes = _isClosed ? null : Take(_id);
        message = bytes;
        return bytes is not null;
    }

    public void Dispose()
    {
        if (_isClosed) return;
        _isClosed = true;
        Close(_id);
    }

    [JSImport("connectionOpen", ModuleName)]
    private static partial int Open(string address);

    [JSImport("connectionState", ModuleName)]
    private static partial int GetState(int id);

    [JSImport("connectionProblem", ModuleName)]
    private static partial string? GetProblem(int id);

    [JSImport("connectionSend", ModuleName)]
    private static partial void Send(int id, [JSMarshalAs<JSType.MemoryView>] Span<byte> message);

    [JSImport("connectionTake", ModuleName)]
    private static partial byte[]? Take(int id);

    [JSImport("connectionClose", ModuleName)]
    private static partial void Close(int id);
}

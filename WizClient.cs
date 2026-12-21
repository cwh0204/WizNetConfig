using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace WizNetConfig;

public sealed record AdapterInfo(string Name, IPAddress Address, IPAddress Mask)
{
    public override string ToString() => $"{Name} ({Address})";
}

public sealed record WizReply(string Mac, IReadOnlyList<string> Lines)
{
    public string? Get(string code) =>
        Lines.FirstOrDefault(l => l.StartsWith(code, StringComparison.Ordinal))?[code.Length..];

    public IEnumerable<string> Errors => Lines.Where(WizClient.IsError);
}

/// <summary>
/// WIZ750SR/WIZ107SR text command protocol over UDP 50001.
/// Requests are broadcast and addressed by MAC, so they work even if the module's IP subnet differs from the PC's.
/// </summary>
public sealed class WizClient(IPAddress localAddress, string searchId = "", IPEndPoint? target = null, Action<string>? log = null)
{
    public const int CommandPort = 50001;
    private const int HeaderLength = 10; // "MA" + 6 byte MAC + CRLF
    private const int ReadChunk = 8;
    private static readonly byte[] BroadcastMac = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF];
    private static readonly string[] SearchCommands = ["MC", "VR", "MN", "LI", "ST"];
    private readonly IPEndPoint _target = target ?? new IPEndPoint(IPAddress.Broadcast, CommandPort);

    public static bool IsError(string line) => line.StartsWith("ER", StringComparison.Ordinal);

    public static List<AdapterInfo> GetAdapters() =>
        (from nic in NetworkInterface.GetAllNetworkInterfaces()
         where nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback
         from ip in nic.GetIPProperties().UnicastAddresses
         where ip.Address.AddressFamily == AddressFamily.InterNetwork
         select new AdapterInfo(nic.Name, ip.Address, ip.IPv4Mask)).ToList();

    public static byte[] BuildFrame(byte[] mac, string searchId, IEnumerable<string> commands)
    {
        var body = $"\r\nPW{(searchId.Length == 0 ? " " : searchId)}\r\n" + string.Concat(commands.Select(c => c + "\r\n"));
        return [.. "MA"u8, .. mac, .. Encoding.ASCII.GetBytes(body)];
    }

    public static WizReply? ParseReply(ReadOnlySpan<byte> data)
    {
        // The raw MAC may itself contain CR/LF bytes, so the header is cut by length, not by splitting.
        if (data.Length < HeaderLength || !data.StartsWith("MA"u8)) return null;
        var lines = Encoding.ASCII.GetString(data[HeaderLength..]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !lines[0].StartsWith("PW", StringComparison.Ordinal)) return null;
        return new WizReply(Convert.ToHexString(data.Slice(2, 6)), lines[1..]);
    }

    public async Task<List<WizReply>> SearchAsync(CancellationToken ct = default)
    {
        using var socket = OpenSocket();
        var found = new Dictionary<string, WizReply>();
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await SendAsync(socket, BroadcastMac, SearchCommands, ct);
            await ReceiveAsync(socket, 800, r => { found[r.Mac] = r; return false; }, ct);
        }
        return [.. found.Values];
    }

    /// <summary>Reads settings. Codes the module does not support are missing from the result.</summary>
    public async Task<Dictionary<string, string>> ReadAsync(string mac, IEnumerable<string> codes, CancellationToken ct = default)
    {
        using var socket = OpenSocket();
        var pending = codes.ToList();
        var values = new Dictionary<string, string>();
        var silent = 0;
        while (pending.Count > 0)
        {
            var chunk = pending.Take(ReadChunk).ToList();
            WizReply? reply = null;
            await SendAsync(socket, Convert.FromHexString(mac), chunk, ct);
            await ReceiveAsync(socket, 800, r =>
            {
                // Ignore late replies to an earlier request.
                if (r.Mac != mac || !(chunk.Any(c => r.Get(c) != null) || r.Errors.Any())) return false;
                reply = r;
                return true;
            }, ct);
            if (reply is null)
            {
                if (++silent == 4) throw new TimeoutException("모듈이 응답하지 않습니다.");
                continue;
            }
            silent = 0;
            foreach (var code in chunk)
                if (reply.Get(code) is { } value)
                {
                    values[code] = value.Trim();
                    pending.Remove(code);
                }
            // The module stops at the first command it rejects: drop that one and ask for the rest again.
            if (reply.Errors.FirstOrDefault() is { } error)
                pending.Remove(chunk.FirstOrDefault(c => error.EndsWith(":" + c, StringComparison.Ordinal))
                               ?? chunk.FirstOrDefault(pending.Contains) ?? "");
        }
        return values;
    }

    /// <summary>Sends the changes, saves and reboots. Returns errors reported by the module; success itself has no reply.</summary>
    public async Task<List<string>> WriteAsync(string mac, IEnumerable<KeyValuePair<string, string>> changes, CancellationToken ct = default)
    {
        using var socket = OpenSocket();
        var errors = new List<string>();
        await SendAsync(socket, Convert.FromHexString(mac), [.. changes.Select(c => c.Key + c.Value), "SV", "RT"], ct);
        await ReceiveAsync(socket, 1000, r =>
        {
            if (r.Mac == mac) errors.AddRange(r.Errors);
            return false;
        }, ct);
        return errors;
    }

    private Socket OpenSocket()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { EnableBroadcast = true };
        try
        {
            if (OperatingSystem.IsWindows())
                socket.IOControl(unchecked((int)0x9800000C), [0], null); // SIO_UDP_CONNRESET off: ICMP errors must not abort receives
            // Binding to the adapter's address is what makes the broadcast leave through that adapter.
            socket.Bind(new IPEndPoint(localAddress, 0));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private async Task SendAsync(Socket socket, byte[] mac, IReadOnlyCollection<string> commands, CancellationToken ct)
    {
        log?.Invoke($"→ [{localAddress}] {Convert.ToHexString(mac)}: {string.Join(' ', commands)}");
        await socket.SendToAsync(BuildFrame(mac, searchId, commands), _target, ct);
    }

    private async Task ReceiveAsync(Socket socket, int milliseconds, Func<WizReply, bool> onReply, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(milliseconds);
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var received = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), timeout.Token);
                if (ParseReply(buffer.AsSpan(0, received.ReceivedBytes)) is not { } reply) continue;
                log?.Invoke($"← [{received.RemoteEndPoint}] {reply.Mac}: {string.Join(' ', reply.Lines)}");
                if (onReply(reply)) return;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Receive window elapsed.
        }
    }
}

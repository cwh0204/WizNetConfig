using System.Net;
using System.Net.Sockets;
using System.Text;

namespace WizNetConfig;

public enum ReceiveMode { Listen, Connect, Udp }

/// <param name="Local">PC address to use, so the right adapter is chosen when subnets overlap.</param>
/// <param name="Port">PC port for Listen and Udp, module port for Connect.</param>
public sealed record ReceiveConfig(ReceiveMode Mode, IPAddress Local, IPAddress Module, int Port, string? Warning = null)
{
    public string Description => Mode switch
    {
        ReceiveMode.Listen => $"모듈이 TCP 클라이언트 → PC가 {Local}:{Port}에서 접속을 기다립니다.",
        ReceiveMode.Connect => $"모듈이 TCP 서버 → PC가 {Module}:{Port}에 접속합니다.",
        _ => $"모듈이 UDP → PC가 {Local}:{Port}에서 받습니다."
    };

    /// <summary>Derives how the PC must connect from the module's settings; null if they are incomplete.</summary>
    public static ReceiveConfig? From(IPAddress adapter, IReadOnlyCollection<IPAddress> localAddresses, IReadOnlyDictionary<string, string> settings)
    {
        string Get(string code) => settings.GetValueOrDefault(code) ?? "";
        if (!IPAddress.TryParse(Get("LI"), out var module)) return null;
        var mode = Get("OP") switch
        {
            "0" => ReceiveMode.Listen,
            "1" or "2" => ReceiveMode.Connect,
            "3" => ReceiveMode.Udp,
            _ => (ReceiveMode?)null
        };
        if (mode is null || !int.TryParse(Get(mode == ReceiveMode.Connect ? "LP" : "RP"), out var port) || port is < 1 or > 65535) return null;
        if (mode == ReceiveMode.Connect) return new ReceiveConfig(mode.Value, adapter, module, port);

        var host = Get("RH");
        if (IPAddress.TryParse(host, out var remote) && localAddresses.Contains(remote))
            return new ReceiveConfig(mode.Value, remote, module, port);
        return new ReceiveConfig(mode.Value, adapter, module, port,
            $"모듈의 원격 호스트({host})가 이 PC의 주소가 아니어서 데이터가 오지 않을 수 있습니다.");
    }
}

/// <summary>Receives what the module forwards from its serial port. Never sends anything to the module.</summary>
public sealed class DataReceiver(ReceiveConfig config, Action<string> onStatus, Action<byte[]> onData)
{
    /// <summary>Runs until cancelled, reconnecting as needed. Throws SocketException if the local port cannot be opened.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await (config.Mode switch
            {
                ReceiveMode.Listen => ListenAsync(ct),
                ReceiveMode.Connect => ConnectAsync(ct),
                _ => UdpAsync(ct)
            });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { ExclusiveAddressUse = true };
        listener.Bind(new IPEndPoint(config.Local, config.Port));
        listener.Listen();
        onStatus("모듈의 접속을 기다리는 중입니다... 계속 접속되지 않으면 Windows 방화벽에서 이 프로그램이 허용되었는지 확인하세요.");

        CancellationTokenSource? current = null;
        var reading = Task.CompletedTask;
        try
        {
            while (true)
            {
                var client = await listener.AcceptAsync(ct);
                var remote = (IPEndPoint)client.RemoteEndPoint!;
                if (!remote.Address.Equals(config.Module))
                {
                    client.Dispose();
                    onStatus($"선택한 모듈이 아닌 {remote.Address}의 접속을 거절했습니다.");
                    continue;
                }
                // After a power cut the old connection never closes by itself, so a new one replaces it.
                current?.Cancel();
                await reading;
                current?.Dispose();
                current = CancellationTokenSource.CreateLinkedTokenSource(ct);
                onStatus($"모듈이 접속했습니다 ({remote}).");
                reading = ReadAndReportAsync(client, current.Token);
            }
        }
        finally
        {
            current?.Cancel();
            await reading;
            current?.Dispose();
        }
    }

    private async Task ReadAndReportAsync(Socket client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                await ReadStreamAsync(client, ct);
                onStatus("모듈이 접속을 끊었습니다. 다시 접속하기를 기다리는 중입니다...");
            }
            catch (SocketException ex)
            {
                onStatus($"접속이 끊겼습니다: {ex.Message} 다시 접속하기를 기다리는 중입니다...");
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        while (true)
        {
            using (var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
            {
                try
                {
                    onStatus("모듈에 접속하는 중입니다...");
                    socket.Bind(new IPEndPoint(config.Local, 0));
                    await socket.ConnectAsync(new IPEndPoint(config.Module, config.Port), ct);
                    onStatus($"모듈에 접속했습니다 ({config.Module}:{config.Port}).");
                    await ReadStreamAsync(socket, ct);
                    onStatus("모듈이 접속을 끊었습니다. 잠시 후 다시 접속합니다.");
                }
                catch (SocketException ex)
                {
                    onStatus($"접속 실패: {ex.Message} 잠시 후 다시 접속합니다.");
                }
            }
            await Task.Delay(2000, ct);
        }
    }

    private async Task ReadStreamAsync(Socket socket, CancellationToken ct)
    {
        socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 10);
        socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 2);
        var buffer = new byte[8192];
        while (await socket.ReceiveAsync(buffer, ct) is > 0 and var count) onData(buffer[..count]);
    }

    private async Task UdpAsync(CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ExclusiveAddressUse = true };
        socket.Bind(new IPEndPoint(config.Local, config.Port));
        onStatus("UDP 데이터를 기다리는 중입니다... 계속 오지 않으면 Windows 방화벽에서 이 프로그램이 허용되었는지 확인하세요.");
        var buffer = new byte[65536];
        while (true)
        {
            var received = await socket.ReceiveFromAsync(buffer, new IPEndPoint(IPAddress.Any, 0), ct);
            if (((IPEndPoint)received.RemoteEndPoint).Address.Equals(config.Module)) onData(buffer[..received.ReceivedBytes]);
        }
    }
}

/// <summary>
/// Turns received chunks into time stamped lines. TCP splits messages arbitrarily, so with a start byte
/// a message that arrives in pieces is joined; data without the start byte is shown as it arrived.
/// </summary>
public sealed class RecordFormatter
{
    private bool _inRecord;
    private bool _any;

    public int Records { get; private set; }

    public string Feed(DateTime time, ReadOnlySpan<byte> data, byte? start, bool hex)
    {
        var text = new StringBuilder();
        while (data.Length > 0)
        {
            var starts = start is { } s && data[0] == s;
            var next = start is { } b ? data[1..].IndexOf(b) : -1;
            var part = next < 0 ? data : data[..(next + 1)];
            if (starts || !_inRecord || start is null)
            {
                if (_any) text.Append("\r\n");
                text.Append($"[{time:HH:mm:ss.fff}] ");
                Records++;
                _any = true;
                _inRecord = starts;
            }
            foreach (var value in part) Append(text, value, hex);
            data = data[part.Length..];
        }
        return text.ToString();
    }

    private static void Append(StringBuilder text, byte value, bool hex)
    {
        if (hex) text.Append($"{value:X2} ");
        else if (value == '\\') text.Append(@"\\");
        else if (value == '\r') text.Append(@"\r");
        else if (value == '\n') text.Append(@"\n");
        else if (value is >= 0x20 and < 0x7F) text.Append((char)value);
        else text.Append($"\\x{value:X2}");
    }
}

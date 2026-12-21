using System.ComponentModel;
using System.Net;
using System.Net.Sockets;

namespace WizNetConfig;

public sealed record Option(string Value, string Text);

/// <summary>One editable module setting, identified by its two letter command code.</summary>
public sealed class SettingField(string group, string code, string label, Func<string, string?> validate, IReadOnlyList<Option>? options = null)
    : INotifyPropertyChanged
{
    private readonly IReadOnlyList<Option>? _known = options;
    private string _value = "";
    private string? _original;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Group => group;
    public string Code => code;
    public string Label => label;
    public IReadOnlyList<Option>? Options { get; private set; }
    public bool IsChoice => _known != null;
    /// <summary>False when the module did not report this setting.</summary>
    public bool IsSupported => _original != null;
    public bool IsChanged => IsSupported && _value != _original;
    public string? Error => IsChanged ? validate(_value) : null;
    public string? Original => _original;

    public string Value
    {
        get => _value;
        set
        {
            _value = value?.Trim() ?? "";
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    public void Load(string? value)
    {
        _original = value;
        // Keep an unknown index visible instead of showing an empty box.
        if (_known != null)
            Options = value == null || _known.Any(o => o.Value == value) ? _known : [.. _known, new Option(value, $"알 수 없음 ({value})")];
        Value = value ?? "";
    }

    public string Display(string? value) => Options?.FirstOrDefault(o => o.Value == value)?.Text ?? value ?? "";

    public static List<SettingField> CreateAll() =>
    [
        Choice("네트워크", "IM", "IP 할당", "고정 IP", "DHCP"),
        new("네트워크", "LI", "IP 주소", HostIp),
        new("네트워크", "SM", "서브넷 마스크", Mask),
        new("네트워크", "GW", "게이트웨이", Ip),
        new("네트워크", "DS", "DNS 서버", Ip),
        Choice("연결", "OP", "동작 모드", "TCP 클라이언트", "TCP 서버", "TCP 혼합", "UDP"),
        Number("연결", "LP", "로컬 포트", 65535),
        new("연결", "RH", "원격 호스트", Host),
        Number("연결", "RP", "원격 포트", 65535),
        Number("연결", "RI", "재접속 간격 (ms)", 65535),
        Number("연결", "IT", "무통신 종료 (초, 0=안 함)", 65535),
        Choice("연결", "KA", "Keep-alive", "사용 안 함", "사용"),
        Number("연결", "KI", "Keep-alive 시작 (ms)", 65535),
        Number("연결", "KE", "Keep-alive 재시도 (ms)", 65535),
        Choice("시리얼", "BR", "통신 속도", "300", "600", "1200", "1800", "2400", "4800", "9600", "14400", "19200",
            "28800", "38400", "57600", "115200", "230400"),
        Choice("시리얼", "DB", "데이터 비트", "7", "8"),
        Choice("시리얼", "PR", "패리티", "없음", "홀수", "짝수"),
        Choice("시리얼", "SB", "정지 비트", "1", "2"),
        Choice("시리얼", "FL", "흐름 제어", "없음", "XON/XOFF", "RTS/CTS"),
        Number("시리얼", "PT", "패킹 시간 (ms, 0=안 함)", 65535),
        Number("시리얼", "PS", "패킹 크기 (0=안 함)", 255),
        new("시리얼", "PD", "패킹 문자 (16진수, 00=안 함)", HexByte),
    ];

    private static SettingField Choice(string group, string code, string label, params string[] texts) =>
        new(group, code, label, _ => null, [.. texts.Select((t, i) => new Option(i.ToString(), t))]);

    private static SettingField Number(string group, string code, string label, int max) =>
        new(group, code, label, v => v.Length > 0 && v.All(char.IsAsciiDigit) && int.TryParse(v, out var n) && n <= max
            ? null : $"0~{max} 사이의 숫자를 입력하세요.");

    // IPAddress.TryParse alone accepts short forms such as "192.168" and octal parts, hence the round trip check.
    private static bool TryIp(string v, out byte[] bytes)
    {
        bytes = [];
        if (!IPAddress.TryParse(v, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork || ip.ToString() != v) return false;
        bytes = ip.GetAddressBytes();
        return true;
    }

    private static string? Ip(string v) => TryIp(v, out _) ? null : "올바른 IP 주소가 아닙니다.";

    private static string? HostIp(string v) =>
        TryIp(v, out var b) && b[0] is > 0 and < 224 and not 127 ? null : "모듈에 쓸 수 있는 IP 주소가 아닙니다.";

    private static string? Mask(string v)
    {
        if (!TryIp(v, out var b)) return "올바른 서브넷 마스크가 아닙니다.";
        var inverted = ~((uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3]);
        return b[0] != 0 && (inverted & (inverted + 1)) == 0 ? null : "올바른 서브넷 마스크가 아닙니다.";
    }

    private static string? Host(string v) =>
        TryIp(v, out _) || (Uri.CheckHostName(v) == UriHostNameType.Dns && v.Any(char.IsAsciiLetter) && v.All(char.IsAscii))
            ? null : "IP 주소나 도메인을 입력하세요.";

    private static string? HexByte(string v) => v.Length == 2 && v.All(char.IsAsciiHexDigit) ? null : "16진수 두 자리를 입력하세요.";
}

using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace WizNetConfig;

public partial class DataPanel : UserControl
{
    private const int MaxHistoryBytes = 100_000;
    private readonly Queue<(DateTime Time, byte[] Data)> _history = new();
    private RecordFormatter _display = new();
    private RecordFormatter _fileFormat = new();
    private StreamWriter? _file;
    private CancellationTokenSource? _running;
    private ReceiveConfig? _config;
    private int _historyBytes;
    private long _totalBytes;

    public DataPanel() => InitializeComponent();

    /// <summary>Applies the selected module's settings. Null means unknown for now and leaves a running reception alone.</summary>
    public void Configure(ReceiveConfig? config)
    {
        if (config != null && config != _config)
        {
            if (_running != null)
            {
                Stop();
                ReceiveStatus.Text = "모듈이나 연결 설정이 바뀌어 수신을 멈췄습니다.";
            }
            ModeText.Text = config.Description;
            WarningText.Text = config.Warning;
            WarningText.Visibility = config.Warning == null ? Visibility.Collapsed : Visibility.Visible;
        }
        _config = config ?? (_running != null ? _config : null);
        if (_config == null)
        {
            ModeText.Text = "모듈을 검색해서 선택하면 연결 방식이 표시됩니다.";
            WarningText.Visibility = Visibility.Collapsed;
        }
        StartButton.IsEnabled = _config != null;
    }

    public void Shutdown()
    {
        Stop();
        CloseFile();
    }

    private byte? StartByte => StartCharBox.Text is [var c] && c < 0x80 ? (byte)c : null;

    private async void OnStartStop(object sender, RoutedEventArgs e)
    {
        if (_running != null)
        {
            Stop();
            ReceiveStatus.Text = "수신을 멈췄습니다.";
            return;
        }
        if (_config == null) return;
        var session = _running = new CancellationTokenSource();
        StartButton.Content = "수신 중지";
        var receiver = new DataReceiver(_config,
            status => { if (_running == session) ReceiveStatus.Text = $"{DateTime.Now:HH:mm:ss} {status}"; },
            data => { if (_running == session) Add(data); });
        try
        {
            await receiver.RunAsync(session.Token);
        }
        catch (SocketException ex)
        {
            if (_running == session)
                ReceiveStatus.Text = ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied
                    ? $"포트 {_config?.Port}을(를) 다른 프로그램이 쓰고 있어 수신을 시작할 수 없습니다."
                    : $"수신을 시작할 수 없습니다: {ex.Message}";
        }
        finally
        {
            if (_running == session) Stop();
        }
    }

    private void Stop()
    {
        _running?.Cancel();
        _running = null;
        StartButton.Content = "수신 시작";
    }

    private void Add(byte[] data)
    {
        var time = DateTime.Now;
        _totalBytes += data.Length;
        _history.Enqueue((time, data));
        _historyBytes += data.Length;
        if (_historyBytes > MaxHistoryBytes)
        {
            // Drop down to half at once, so the full redraw stays rare.
            while (_historyBytes > MaxHistoryBytes / 2) _historyBytes -= _history.Dequeue().Data.Length;
            Redraw();
        }
        else
        {
            DataBox.AppendText(_display.Feed(time, data, StartByte, HexBox.IsChecked == true));
            DataBox.ScrollToEnd();
        }
        ShowCount();

        if (_file == null) return;
        try
        {
            _file.Write(_fileFormat.Feed(time, data, StartByte, hex: false));
            _file.Flush();
        }
        catch (IOException ex)
        {
            CloseFile();
            MessageBox.Show($"파일 저장을 멈췄습니다: {ex.Message}", "파일에 저장", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Redraw()
    {
        _display = new RecordFormatter();
        var text = new StringBuilder();
        foreach (var (time, data) in _history) text.Append(_display.Feed(time, data, StartByte, HexBox.IsChecked == true));
        DataBox.Text = text.ToString();
        DataBox.ScrollToEnd();
    }

    private void ShowCount() => CountText.Text = $"화면에 {_display.Records:N0}건 · 지금까지 {_totalBytes:N0}바이트 수신";

    private void OnFormatChanged(object sender, RoutedEventArgs e)
    {
        // Also raised while the XAML is still loading.
        if (!IsInitialized) return;
        Redraw();
        ShowCount();
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        _history.Clear();
        _historyBytes = 0;
        _totalBytes = 0;
        Redraw();
        ShowCount();
    }

    private void OnFileToggled(object sender, RoutedEventArgs e)
    {
        if (FileBox.IsChecked != true)
        {
            CloseFile();
            return;
        }
        var dialog = new SaveFileDialog
        {
            FileName = $"wiznet_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
            Filter = "텍스트 파일 (*.txt)|*.txt|모든 파일 (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true)
        {
            FileBox.IsChecked = false;
            return;
        }
        try
        {
            _file = new StreamWriter(dialog.FileName, append: false, new UTF8Encoding(false));
            _fileFormat = new RecordFormatter();
            FileBox.ToolTip = dialog.FileName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FileBox.IsChecked = false;
            MessageBox.Show($"파일을 열 수 없습니다: {ex.Message}", "파일에 저장", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void CloseFile()
    {
        try
        {
            _file?.Dispose();
        }
        catch (IOException)
        {
            // Every write was flushed already; a failing disk was reported there.
        }
        _file = null;
        FileBox.IsChecked = false;
        FileBox.ToolTip = null;
    }
}

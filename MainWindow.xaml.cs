using System.ComponentModel;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace WizNetConfig;

public sealed record Device(string Mac, string Model, string Version, string Ip, AdapterInfo Adapter, string SearchId)
{
    public string MacText => string.Join(':', Mac.Chunk(2).Select(c => new string(c)));
}

public partial class MainWindow : Window
{
    private const string AllAdapters = "전체 어댑터";
    private static readonly string[] AddressCodes = ["LI", "SM", "GW", "DS"];
    private readonly List<SettingField> _fields = SettingField.CreateAll();
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();
        var view = new ListCollectionView(_fields);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(SettingField.Group)));
        SettingsList.ItemsSource = view;
        RefreshAdapters();
    }

    private Device? Selected => DeviceList.SelectedItem as Device;

    private WizClient ClientFor(Device d) => new(d.Adapter.Address, d.SearchId, log: Log);

    private async void OnLoaded(object sender, RoutedEventArgs e) => await RunAsync(SearchAsync);

    private async void OnSearch(object sender, RoutedEventArgs e) => await RunAsync(SearchAsync);

    private async void OnReload(object sender, RoutedEventArgs e) => await RunAsync(LoadSelectedAsync);

    private async void OnSave(object sender, RoutedEventArgs e) => await RunAsync(SaveAsync);

    private void OnClosed(object? sender, EventArgs e) => DataView.Shutdown();

    private void OnAdaptersOpened(object? sender, EventArgs e) => RefreshAdapters();

    private async void OnDeviceSelected(object sender, SelectionChangedEventArgs e)
    {
        // While busy, the running operation loads the settings itself.
        if (!_busy) await RunAsync(LoadSelectedAsync);
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (_busy) return;
        SetBusy(true);
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException)
        {
            Log("오류: " + ex.Message);
            StatusText.Text = "오류: " + ex.Message;
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        Toolbar.IsEnabled = DeviceList.IsEnabled = !busy;
        Actions.IsEnabled = !busy && Selected != null;
        SettingsPanel.IsEnabled = !busy && _fields.Any(f => f.IsSupported);
    }

    private void RefreshAdapters()
    {
        var selected = AdapterBox.SelectedItem;
        AdapterBox.ItemsSource = new object[] { AllAdapters }.Concat(WizClient.GetAdapters()).ToList();
        AdapterBox.SelectedItem = selected;
        if (AdapterBox.SelectedItem == null) AdapterBox.SelectedIndex = 0;
    }

    private async Task SearchAsync()
    {
        RefreshAdapters();
        var searchId = SearchIdBox.Text.Trim();
        if (!searchId.All(char.IsAscii))
        {
            StatusText.Text = "검색 ID는 영문과 숫자로 입력하세요.";
            return;
        }
        var adapters = AdapterBox.SelectedItem is AdapterInfo one ? [one] : WizClient.GetAdapters();
        DeviceList.ItemsSource = null;
        ShowSettings(null);
        StatusText.Text = "모듈을 찾는 중입니다...";

        var results = await Task.WhenAll(adapters.Select(a => SearchOnAsync(a, searchId)));
        // The same module can answer through several adapters.
        var devices = results.SelectMany(r => r).DistinctBy(d => d.Mac).OrderBy(d => d.Mac).ToList();
        DeviceList.ItemsSource = devices;

        if (devices.Count == 0)
        {
            StatusText.Text = adapters.Count == 0
                ? "연결된 네트워크 어댑터가 없습니다. 랜선과 모듈 전원을 확인하세요."
                : "모듈을 찾지 못했습니다. 전원과 랜선, 검색 ID, Windows 방화벽에서 이 프로그램이 허용되었는지 확인하세요.";
            return;
        }
        if (devices.Count == 1)
        {
            DeviceList.SelectedIndex = 0;
            await LoadSelectedAsync();
        }
        else StatusText.Text = $"모듈 {devices.Count}개를 찾았습니다. 설정할 모듈을 선택하세요.";
    }

    private async Task<List<Device>> SearchOnAsync(AdapterInfo adapter, string searchId)
    {
        try
        {
            var replies = await new WizClient(adapter.Address, searchId, log: Log).SearchAsync();
            return [.. replies.Select(r => new Device(r.Mac, r.Get("MN") ?? "?", r.Get("VR") ?? "?", r.Get("LI") ?? "?", adapter, searchId))];
        }
        catch (SocketException ex)
        {
            // One unusable adapter must not stop the search on the others.
            Log($"[{adapter}] 검색 실패: {ex.Message}");
            return [];
        }
    }

    private async Task LoadSelectedAsync()
    {
        ShowSettings(null);
        if (Selected is not { } device) return;
        StatusText.Text = $"{device.Model} 설정을 읽는 중입니다...";
        ShowSettings(await ClientFor(device).ReadAsync(device.Mac, _fields.Select(f => f.Code)));
        StatusText.Text = $"{device.Model} ({device.MacText}) 설정을 읽었습니다. 연결: {device.Adapter}";
    }

    private void ShowSettings(Dictionary<string, string>? values)
    {
        foreach (var field in _fields) field.Load(values?.GetValueOrDefault(field.Code));
        DataView.Configure(values != null && Selected is { } device
            ? ReceiveConfig.From(device.Adapter.Address, [.. WizClient.GetAdapters().Select(a => a.Address)], values)
            : null);
    }

    private async Task SaveAsync()
    {
        if (Selected is not { } device) return;
        var changed = _fields.Where(f => f.IsChanged).ToList();
        if (changed.Count == 0)
        {
            StatusText.Text = "변경한 항목이 없습니다.";
            return;
        }
        if (changed.FirstOrDefault(f => f.Error != null) is { } invalid)
        {
            StatusText.Text = $"{invalid.Label}: {invalid.Error}";
            return;
        }
        var summary = string.Join("\n", changed.Select(f => $"• {f.Label}: {f.Display(f.Original)} → {f.Display(f.Value)}"));
        if (MessageBox.Show(this, $"{device.Model} ({device.MacText})에 저장하고 모듈을 재시작할까요?\n\n{summary}", Title,
                MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;

        var changes = changed.ToDictionary(f => f.Code, f => f.Value);
        StatusText.Text = "설정을 저장하고 모듈을 재시작하는 중입니다...";
        var client = ClientFor(device);
        var errors = await client.WriteAsync(device.Mac, changes);

        // Read back only after the reboot, so the check covers what was really stored.
        await Task.Delay(3000);
        var actual = await ReadAfterRebootAsync(client, device.Mac);
        ShowSettings(actual);
        if (actual.TryGetValue("LI", out var ip)) UpdateSelected(device with { Ip = ip });

        // With DHCP the module replaces the address settings by itself.
        var dhcp = actual.GetValueOrDefault("IM") == "1";
        var failed = changed.Where(f => !(dhcp && AddressCodes.Contains(f.Code))
            && !string.Equals(actual.GetValueOrDefault(f.Code), changes[f.Code], StringComparison.OrdinalIgnoreCase)).ToList();
        StatusText.Text = (failed.Count, errors.Count) switch
        {
            (0, 0) => "저장했습니다. 재시작한 모듈에서 다시 읽어 값을 확인했습니다.",
            (0, _) => $"값은 반영됐지만 모듈이 오류를 보고했습니다: {string.Join(", ", errors)}",
            _ => $"반영되지 않은 항목: {string.Join(", ", failed.Select(f => f.Label))}"
                 + (errors.Count > 0 ? $" (모듈 오류: {string.Join(", ", errors)})" : "")
        };
    }

    private async Task<Dictionary<string, string>> ReadAfterRebootAsync(WizClient client, string mac)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await client.ReadAsync(mac, _fields.Select(f => f.Code));
            }
            catch (Exception ex) when (attempt < 5 && ex is SocketException or TimeoutException)
            {
                // A directly cabled adapter loses its link and address while the module reboots.
                await Task.Delay(1000);
            }
            catch (Exception ex) when (ex is SocketException or TimeoutException)
            {
                ShowSettings(null);
                throw new TimeoutException("재시작 후 모듈이 응답하지 않아 저장 여부를 확인하지 못했습니다. 잠시 후 다시 검색하세요.", ex);
            }
        }
    }

    private void UpdateSelected(Device updated)
    {
        DeviceList.ItemsSource = DeviceList.Items.Cast<Device>().Select(d => d.Mac == updated.Mac ? updated : d).ToList();
        DeviceList.SelectedItem = updated;
    }

    private void Log(string message)
    {
        LogBox.AppendText($"{DateTime.Now:HH:mm:ss.fff} {message}\n");
        LogBox.ScrollToEnd();
    }
}

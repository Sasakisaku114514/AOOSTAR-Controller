using System.Windows;
using AOOSTAR.UI.Services;
using AOOSTAR.UI.Services.Localization;

namespace AOOSTAR.UI.Views;

public partial class AccountWindow : Window
{
    private readonly CloudClient _api = CloudClient.Current;
    private readonly CancellationTokenSource _life = new();
    public AccountWindow()
    {
        InitializeComponent();
        VersionText.Text = UpdateInfo.Installed;
        UpdateButton.IsEnabled = _api.Enabled;
        System.ComponentModel.PropertyChangedEventManager.AddHandler(LocalizerHost.Instance, RefreshLanguage, string.Empty);
        Closed += (_, _) =>
        {
            System.ComponentModel.PropertyChangedEventManager.RemoveHandler(LocalizerHost.Instance, RefreshLanguage, string.Empty);
            _life.Cancel();
            _life.Dispose();
            Secret.Clear();
        };
        Render();
        if (!_api.Enabled) { Form.IsEnabled = false; SetResult("Offline"); }
        else if (_api.User != null) Loaded += async (_, _) => await Run(_api.Validate);
    }
    private async void CheckUpdate(object sender, RoutedEventArgs e)
    {
        if (!UpdateButton.IsEnabled || _life.IsCancellationRequested) return;
        UpdateButton.IsEnabled = false;
        SetUpdate("Checking");
        using var check = CancellationTokenSource.CreateLinkedTokenSource(_life.Token);
        check.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var info = await _api.CheckUpdate(check.Token);
            var status = info.Status(UpdateInfo.Installed);
            SetUpdate(status, status == "NewVersion" ? "  " + info.Version : "");
        }
        catch (CloudError ex) { SetUpdate(ex.Message); }
        catch (OperationCanceledException) { if (!_life.IsCancellationRequested) SetUpdate("Timeout"); }
        catch (Exception) { SetUpdate("Service"); }
        finally { if (!_life.IsCancellationRequested) UpdateButton.IsEnabled = _api.Enabled; }
    }

    private string _resultKey = "";
    private string _updateKey = "";
    private string _versionSuffix = "";

    private void SetResult(string key)
    {
        if (_life.IsCancellationRequested) return;
        _resultKey = key;
        Result.Text = key is "" or "…" ? key : PlatformText.Get(key);
    }

    private void SetUpdate(string key, string suffix = "")
    {
        if (_life.IsCancellationRequested) return;
        _updateKey = key;
        _versionSuffix = suffix;
        UpdateStatus.Text = key.Length == 0 ? "" : PlatformText.Get(key) + suffix;
    }

    private void RefreshLanguage(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        SetResult(_resultKey);
        SetUpdate(_updateKey, _versionSuffix);
    }
    private void Render()
    {
        Guest.Visibility = _api.User == null ? Visibility.Visible : Visibility.Collapsed;
        Member.Visibility = _api.User == null ? Visibility.Collapsed : Visibility.Visible;
        Identity.Text = _api.User?.Email ?? "";
        if (_api.User == null) Body.Clear();
    }
    private async Task Run(Func<CancellationToken, Task> action)
    {
        if (!Form.IsEnabled || _life.IsCancellationRequested) return;
        Form.IsEnabled = false;
        SetResult("…");
        try { await action(_life.Token); SetResult(""); }
        catch (CloudError ex) { SetResult(ex.Message); }
        catch (OperationCanceledException) { SetResult("Timeout"); }
        catch (Exception) { SetResult("Service"); }
        finally
        {
            if (!_life.IsCancellationRequested) { Secret.Clear(); Render(); Form.IsEnabled = true; }
        }
    }
    private async void Login(object sender, RoutedEventArgs e) =>
        await Run(ct => _api.SignIn(Email.Text, Secret.Password, false, ct));
    private async void Register(object sender, RoutedEventArgs e) =>
        await Run(ct => _api.SignIn(Email.Text, Secret.Password, true, ct));
    private async void Switch(object sender, RoutedEventArgs e)
    {
        await Run(_api.SignOut);
        if (_life.IsCancellationRequested) return;
        Email.Clear();
        Email.Focus();
    }
    private async void Logout(object sender, RoutedEventArgs e) => await Run(_api.SignOut);
    private async void Send(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(Body.Text)) { SetResult("Feedback"); return; }
        await Run(ct => _api.Feedback(Body.Text.Trim(), ct));
        if (!_life.IsCancellationRequested && Result.Text.Length == 0) { Body.Clear(); SetResult("Sent"); }
    }
}

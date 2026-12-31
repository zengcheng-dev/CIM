using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using Android.Views;
using Avalonia;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using CIM.Core;
using CIM.Infrastructure;
using CIM.Mobile;
using Button = Avalonia.Controls.Button;
using Avalonia.Controls.Platform;

namespace CIM.Droid;

public sealed class MobileApp : Avalonia.Application
{
    public override void Initialize()
    {
        Styles.Add(new FluentTheme());
        RequestedThemeVariant = ThemeVariant.Light;
    }
}

[Activity(Label = "CIM", Theme = "@style/CimTheme", MainLauncher = true, Exported = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.SmallestScreenSize |
        ConfigChanges.ScreenLayout | ConfigChanges.UiMode | ConfigChanges.KeyboardHidden | ConfigChanges.Density,
    WindowSoftInputMode = SoftInput.AdjustResize)]
[IntentFilter([Android.Content.Intent.ActionSend, Android.Content.Intent.ActionSendMultiple],
    Categories = [Android.Content.Intent.CategoryDefault], DataMimeType = "*/*")]
public sealed partial class MainActivity : AvaloniaMainActivity<MobileApp>
{
    private const string LanPermission = "android.permission.ACCESS_LOCAL_NETWORK";
    private const int NetworkRequest = 1002;
    private ContentControl _host = null!;
    private AndroidFiles _files = null!;
    private MobileNetwork? _network;
    private MobileShell? _shell;
    private ChatNode? _node;
    private bool _closed, _busy, _denied, _resumed;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        _files = new AndroidFiles(this);
        _notificationRoom = _files.NotificationRoom(Intent) ?? savedInstanceState?.GetString("cim.pending-room");
        if (_notificationRoom != null)
            Intent = new Intent(this, typeof(MainActivity)).SetAction(Android.Content.Intent.ActionMain);
        RestoreShares(savedInstanceState);
        _host = new ContentControl
        {
            Background = Brushes.White,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        var lifetime = (ISingleViewApplicationLifetime)Avalonia.Application.Current!.ApplicationLifetime!;
        _host.AttachedToVisualTree += (_, _) =>
        {
            if (TopLevel.GetTopLevel(_host) is not { } top) return;
            top.BackRequested += (_, e) => { if (_shell?.GoBack() == true) e.Handled = true; };
            // Android 15+ enforces edge-to-edge for modern apps. AdjustResize alone
            // leaves the input field underneath the IME. Avalonia reports logical
            // units with the navigation bar already removed from the keyboard height.
            if (OperatingSystem.IsAndroidVersionAtLeast(35) && top.InputPane is { } pane)
            {
                pane.StateChanged += (_, e) =>
                    FitKeyboard(e.NewState == InputPaneState.Open ? e.EndRect.Height : 0);
                top.SizeChanged += (_, _) => FitKeyboard(pane.OccludedRect.Height);
                FitKeyboard(pane.OccludedRect.Height);
            }
        };
        lifetime.MainView = _host;
        _ = LoadAsync();
    }

    private void FitKeyboard(double height)
    {
        if (_closed) return;
        _host.Margin = new Thickness(0, 0, 0, Math.Max(0, height));
        if (_host.Content is ScrollViewer { Content: StackPanel form } && form.Children.Count >= 5)
        {
            var visible = height < 1;
            for (int i = 0; i < 3; i++) form.Children[i].IsVisible = visible;
            form.Margin = new Thickness(28, visible ? 28 : 8);
            form.Spacing = visible ? 18 : 10;
        }
    }

    private async Task LoadAsync()
    {
        if (_busy || _closed) return;
        _busy = true;
        _host.Content = Welcome("正在打开本机资料…");
        try
        {
            var path = Path.Combine(FilesDir!.CanonicalPath, "CIM");
            var device = LanClient.AndroidDevice(Resources?.Configuration?.SmallestScreenWidthDp ?? 0);
            var node = await Task.Run(() => LanClient.Create(path, device: device));
            if (_closed) { await node.DisposeAsync(); return; }
            _node = node;
        }
        catch (Exception e)
        {
            Report(e);
            var message = e is System.Security.Cryptography.CryptographicException
                ? "无法加载本机设备身份。请保留应用数据，不要卸载 CIM。"
                : "无法打开本机资料，请检查存储空间。";
            if (!_closed) _host.Content = Welcome(message, "重试", () => _ = LoadAsync());
            return;
        }
        finally { _busy = false; }
        Present();
    }

    private bool Permitted => (int)Build.VERSION.SdkInt < 37 || CheckSelfPermission(LanPermission) == Permission.Granted;

    private void Present()
    {
        if (_closed || _node == null || _shell != null || _busy) return;
        if (!Permitted)
        {
            _host.Content = Welcome("CIM 需要局域网权限，才能发现同一网络里的成员、聊天和收发文件。",
                _denied ? "打开应用设置" : "允许访问局域网", () =>
                {
                    if (!_denied) RequestPermissions([LanPermission], NetworkRequest);
                    else StartActivity(new Intent(Android.Provider.Settings.ActionApplicationDetailsSettings,
                        Android.Net.Uri.Parse("package:" + PackageName)));
                });
        }
        else if (!ChatNode.IsValidNickname(_node.Name))
        {
            var name = new TextBox
            {
                Name = "Nickname", Watermark = "输入你的昵称", FontSize = 16, CornerRadius = new(14),
                Background = Brush.Parse("#F1F4F9"), MinHeight = 50, Padding = new(14, 10),
                VerticalContentAlignment = VerticalAlignment.Center, MaxLength = 24, BorderThickness = new(0)
            };
            _host.Content = Welcome("和同一网络里的电脑、手机和平板聊天，文件和记录保存在这台设备上。",
                "进入局域网", () => _ = ConnectAsync(name.Text ?? ""), name);
        }
        else _ = ConnectAsync(_node.Name);
    }

    private async Task ConnectAsync(string name)
    {
        if (_busy || _closed || _node is not { } node) return;
        // Start validates and saves once on the worker thread. Avoid a second SQLite write on the UI thread.
        if (!ChatNode.IsValidNickname(name)) return;
        _busy = true;
        _host.Content = Welcome("正在加入局域网…");
        try
        {
            _network = new MobileNetwork(this);
            await Task.Run(() => { node.EnableAutoReceive(); node.Start(name); });
            if (_closed) { await DisconnectAsync(); return; }
            _shell = new MobileShell(node, _files);
            if (!_resumed) _shell.SetActive(false);
            _host.Content = _shell;
            _ = _shell.CheckUpdatesOnStartupAsync();
            ResumeNotifications();
            _ = DeliverSharesAsync();
        }
        catch (Exception e)
        {
            Report(e);
            await DisconnectAsync();
            if (!_closed) _host.Content = Welcome("未能加入局域网，请检查网络和应用权限。", "重新连接", () => _ = LoadAsync());
        }
        finally { _busy = false; }
    }

    private static ScrollViewer Welcome(string message, string? label = null, Action? next = null, TextBox? input = null)
    {
        var form = new StackPanel
        {
            MaxWidth = 360, Margin = new(28), Spacing = 18,
            Children =
            {
                new Border { Background = Brush.Parse("#2169F5"), Width = 72, Height = 72, CornerRadius = new(23),
                    HorizontalAlignment = HorizontalAlignment.Left, Child = MobileIcon.Make("hall", 43, "White") },
                new TextBlock { Text = "CIM", FontSize = 34, FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#182841") },
                new TextBlock { Text = message, FontSize = 16, TextWrapping = TextWrapping.Wrap,
                    Foreground = Brush.Parse("#536781"), LineHeight = 25 }
            }
        };
        if (input != null) form.Children.Add(input);
        if (next != null)
        {
            var button = new Button
            {
                Content = label, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center, Height = 50, FontSize = 16,
                Background = Brush.Parse("#2169F5"), Foreground = Brushes.White, CornerRadius = new(14)
            };
            button.Click += (_, _) => next();
            if (input != null)
            {
                button.IsEnabled = false;
                input.TextChanged += (_, _) => button.IsEnabled = ChatNode.IsValidNickname(input.Text);
            }
            form.Children.Add(button);
        }
        return new ScrollViewer { Content = form, VerticalAlignment = VerticalAlignment.Center };
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == NetworkRequest) { _denied = !Permitted; Present(); }
        else _files?.OnDownloadPermission(requestCode);
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        if (!_files.OnResult(requestCode, resultCode, data)) base.OnActivityResult(requestCode, resultCode, data);
    }

    protected override void OnResume()
    {
        base.OnResume();
        _resumed = true;
        // Select the destination before the former conversation becomes active
        // and clears its own unread count and notification.
        ResumeNotifications();
        _shell?.SetActive(true);
        if (_denied && Permitted) Present();
        _ = DeliverSharesAsync();
    }

    protected override void OnPause()
    {
        _resumed = false;
        _shell?.SetActive(false);
        _files?.PausePreview();
        base.OnPause();
    }

    protected override void OnDestroy()
    {
        _closed = true;
        if (_prepared != null) AndroidFiles.Discard(_prepared);
        _prepared = null;
        _shell?.Dispose();
        _files?.Dispose();
        _host.Content = null;
        if (!_busy) _ = DisconnectAsync();
        base.OnDestroy();
    }

    private async Task DisconnectAsync()
    {
        var node = Interlocked.Exchange(ref _node, null);
        var network = Interlocked.Exchange(ref _network, null);
        try { if (node != null) await node.DisposeAsync(); }
        catch (Exception e) { Report(e); }
        finally { network?.Dispose(); }
    }

    private static void Report(Exception e) => Android.Util.Log.Error("CIM", e.ToString());
}

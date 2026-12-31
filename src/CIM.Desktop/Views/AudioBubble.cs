using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using IconPath = Avalonia.Controls.Shapes.Path;

namespace CIM.Desktop;

public sealed class AudioBubble : Border
{
    public static bool IsSupported { get; } = OperatingSystem.IsWindows() &&
        File.Exists(Path.Combine(Environment.SystemDirectory, "mfplay.dll"));
    internal static bool IsAudioName(string name) => LocalAudio.IsAudioName(name);

    public AudioBubble()
    {
        // The template is shared by all messages. Only materialize controls for saved audio.
        DataContextChanged += (_, _) =>
        {
            Child = DataContext is Bubble { IsAudio: true } bubble ? new PlayerBar(bubble) : null;
        };
    }

    private sealed class PlayerBar : Grid
    {
        private static PlayerBar? _active;
        private static readonly Geometry PlayIcon = Geometry.Parse("M1,0 L12,7 L1,14 Z");
        private static readonly Geometry PauseIcon = Geometry.Parse("M0,0 H4 V14 H0 Z M8,0 H12 V14 H8 Z");
        private static readonly Geometry StopIcon = Geometry.Parse("M0,0 H12 V12 H0 Z");
        private readonly Button _toggle = new()
        {
            Classes = { "primary" }, Width = 34, Height = 34, Padding = new(0), CornerRadius = new(17),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        private readonly IconPath _icon = new() { Fill = Brushes.White };
        private readonly TextBlock _clock = new() { FontSize = 11, Foreground = Brush.Parse("#536681") };
        private readonly Slider _seek = new()
        {
            Minimum = 0, Maximum = 1, MinHeight = 0, Height = 32, IsEnabled = false,
            SmallChange = 1, LargeChange = 5, Foreground = Brush.Parse("#2169F5")
        };
        private readonly string _path;
        private Window? _owner;
        private MediaFoundationPlayer? _player;
        private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(125) };
        private long _request, _opening, _seekDue;
        private bool _updating, _playing, _seenPlaying;

        public PlayerBar(Bubble bubble)
        {
            _path = bubble.Message.LocalPath!;
            Width = 228;
            Height = 62;
            ColumnDefinitions = new("44,*,Auto");
            RowDefinitions = new("25,37");
            var title = new TextBlock
            {
                Text = bubble.Message.FileName, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = Brush.Parse("#1C3D66"), Margin = new(4, 0, 5, 0), VerticalAlignment = VerticalAlignment.Bottom
            };
            _clock.Margin = new(0, 0, 4, 0);
            _clock.VerticalAlignment = VerticalAlignment.Bottom;
            _seek.VerticalAlignment = VerticalAlignment.Top;
            _toggle.Content = _icon;
            SetRowSpan(_toggle, 2);
            SetColumn(title, 1);
            SetColumn(_clock, 2);
            SetColumn(_seek, 1);
            SetColumnSpan(_seek, 2);
            SetRow(_seek, 1);
            Children.Add(_toggle);
            Children.Add(title);
            Children.Add(_clock);
            Children.Add(_seek);
            ToolTip.SetTip(title, $"{bubble.Message.FileName}  ·  {bubble.Size}");
            AutomationProperties.SetName(_seek, "音频播放进度");
            SetAction(PlayIcon, "播放音频");
            _clock.Text = "00:00 / --:--";
            _toggle.Click += (_, _) => Toggle();
            _seek.ValueChanged += (_, _) =>
            {
                if (_updating || !_seek.IsEnabled) return;
                _seekDue = Environment.TickCount64 + 75;
                ShowTime();
                _timer.Start();
            };
            _timer.Tick += (_, _) =>
            {
                try { Update(); }
                catch (Exception) { Failed(); }
            };
            DetachedFromVisualTree += (_, _) => Stop();
        }

        private void SetAction(Geometry icon, string label)
        {
            _icon.Data = icon;
            ToolTip.SetTip(_toggle, label);
            AutomationProperties.SetName(_toggle, label);
        }

        private async void Toggle()
        {
            var request = _request;
            try
            {
                if (_active == this)
                {
                    if (_player == null || _player.Duration == TimeSpan.Zero) { Stop(); return; }
                    if (_seekDue != 0) CommitSeek(_player);
                    if (_playing)
                    {
                        _player.Pause();
                        _timer.Stop();
                        _playing = false;
                        SetAction(PlayIcon, "继续播放");
                    }
                    else Play(_player);
                    return;
                }
                if (!IsEffectivelyVisible || TopLevel.GetTopLevel(this) is not Window owner ||
                    !owner.IsVisible || owner.WindowState == WindowState.Minimized) return;
                _active?.Stop();
                _active = this;
                _owner = owner;
                owner.PropertyChanged += OwnerChanged;
                SetAction(StopIcon, "取消加载");
                _clock.Text = "加载中…";
                ToolTip.SetTip(_clock, null);
                var file = await Task.Run(() => LocalAudio.Open(_path));
                // A second click, a conversation change, or hiding the window cancels this request.
                if (request != _request) { file.Dispose(); return; }
                if (!IsEffectivelyVisible) { file.Dispose(); Stop(); return; }
                _player = MediaFoundationPlayer.OpenAudio(file);
                _opening = Environment.TickCount64;
                _timer.Start();
                Update();
            }
            catch (Exception) { if (request == _request) Failed(); }
        }

        private void Play(MediaFoundationPlayer player)
        {
            player.Play();
            _playing = true;
            _seenPlaying = false;
            _opening = Environment.TickCount64;
            SetAction(PauseIcon, "暂停播放");
            _timer.Start();
        }

        private void Update()
        {
            if (_player is not { } player) return;
            if (!IsEffectivelyVisible) { Stop(); return; }
            if (player.Duration == TimeSpan.Zero)
            {
                if (!player.Prepare())
                {
                    if (Environment.TickCount64 - _opening > 8_000) throw new TimeoutException();
                    return;
                }
                _seek.Maximum = player.Duration.TotalSeconds;
                _seek.IsEnabled = true;
                ShowTime();
                Play(player);
                return;
            }
            if (_seekDue != 0)
            {
                if (Environment.TickCount64 >= _seekDue) CommitSeek(player);
                return;
            }
            if (!_playing) { _timer.Stop(); return; }
            var state = player.PlaybackState;
            if (state == MediaFoundationPlayer.State.Playing) _seenPlaying = true;
            else if (state == MediaFoundationPlayer.State.Stopped && (_seenPlaying ||
                Environment.TickCount64 - _opening > 2_000)) { Stop(); return; }
            else if (Environment.TickCount64 - _opening > 8_000) throw new TimeoutException();
            _updating = true;
            try { _seek.Value = player.Position.TotalSeconds; }
            finally { _updating = false; }
            ShowTime();
        }

        private void CommitSeek(MediaFoundationPlayer player)
        {
            _seekDue = 0;
            player.Seek(TimeSpan.FromSeconds(_seek.Value));
        }

        private void ShowTime()
        {
            var format = _seek.Maximum >= 3600 ? @"hh\:mm\:ss" : @"mm\:ss";
            _clock.Text = TimeSpan.FromSeconds(_seek.Value).ToString(format) + " / " +
                TimeSpan.FromSeconds(_seek.Maximum).ToString(format);
        }

        private void OwnerChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            if ((e.Property == Window.WindowStateProperty || e.Property == IsVisibleProperty) &&
                _owner is { } owner && (!owner.IsVisible || owner.WindowState == WindowState.Minimized))
                Stop();
        }

        private void Stop()
        {
            if (_active != this) return;
            _active = null;
            _request++;
            _timer.Stop();
            if (_owner != null) _owner.PropertyChanged -= OwnerChanged;
            _owner = null;
            try { _player?.Dispose(); }
            catch (Exception) { /* The window or audio endpoint may already be gone. */ }
            _player = null;
            _playing = false;
            _seekDue = 0;
            var prepared = _seek.IsEnabled;
            _seek.IsEnabled = false;
            _seek.Value = 0;
            if (prepared) ShowTime();
            else _clock.Text = "00:00 / --:--";
            SetAction(PlayIcon, "播放音频");
        }

        private void Failed()
        {
            Stop();
            _clock.Text = "无法播放";
            ToolTip.SetTip(_clock, "请检查本地文件是否完整，以及 Windows 是否支持此音频编码。");
        }
    }
}

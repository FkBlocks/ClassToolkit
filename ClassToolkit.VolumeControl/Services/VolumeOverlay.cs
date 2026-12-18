using ClassToolkit.Core.Services;
using System.Windows.Threading;

namespace ClassToolkit.VolumeControl.Services;

/// <summary>
/// 音量条管理器：持有左右两个音量条窗口与后台音频监控，统一处理三态状态机：
///   大隐藏（正常状态，完全看不到） / 小隐藏（侧边半隐，可点击唤醒） / 完整显示。
/// 规则：
///   - 媒体开始播放：完整显示，5 秒无操作后进入小隐藏（从侧边可唤醒）；
///   - 小隐藏期间媒体结束：5 秒无操作后进入大隐藏；
///   - 完整显示期间媒体结束：5 秒无操作后进入大隐藏；
///   - 手动召唤（工具菜单）：完整显示，5 秒无操作后按媒体状态进入小隐藏/大隐藏。
/// </summary>
public sealed class VolumeOverlay : IDisposable
{
    private const double IdleSeconds = 5;

    private enum OverlayState
    {
        BigHidden,
        SmallHidden,
        Full
    }

    private readonly AudioMonitor _monitor;
    private readonly VolumeBarWindow _left;
    private readonly VolumeBarWindow _right;
    private readonly DispatcherTimer _timer;

    private OverlayState _state = OverlayState.BigHidden;
    private bool _lastMedia;
    private bool _dragging;
    private DateTime _lastActiveUtc = DateTime.UtcNow;
    private double _shownVolume = -1;
    private bool _shownMuted;
    private bool _disposed;

    public VolumeOverlay()
    {
        _monitor = new AudioMonitor();

        // 等后台线程完成首次音量/静音读取，避免启动时先闪一下默认值
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (!_monitor.IsReady && wait.ElapsedMilliseconds < 600)
        {
            Thread.Sleep(10);
        }

        _left = new VolumeBarWindow(isLeft: true);
        _right = new VolumeBarWindow(isLeft: false);

        foreach (var window in new[] { _left, _right })
        {
            window.VolumeChanged += OnVolumeChanged;
            window.Interacted += OnInteracted;
            window.DragStateChanged += OnDragStateChanged;
            window.HideRequested += OnHideRequested;
            window.RestoreRequested += OnRestoreRequested;
            window.MuteToggleRequested += OnMuteToggleRequested;
            window.Show();
        }

        ApplyVolume(_monitor.Volume);
        ApplyMuted(_monitor.Muted);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += OnTick;
        _timer.Start();
    }

    /// <summary>
    /// 手动召唤音量条：完整显示并重新计时。
    /// 之后 5 秒无操作：媒体播放中进入小隐藏，否则进入大隐藏。
    /// </summary>
    public void ShowManually()
    {
        if (_disposed) return;
        _lastActiveUtc = DateTime.UtcNow;
        SetState(OverlayState.Full);
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_disposed) return;

        bool media = _monitor.IsMediaPlaying;

        // 未在拖动时，把系统音量和静音状态同步到两个窗口
        if (!_dragging)
        {
            float volume = _monitor.Volume;
            if (_shownVolume < 0 || Math.Abs(volume - _shownVolume) > 0.0005)
            {
                ApplyVolume(volume);
            }

            bool muted = _monitor.Muted;
            if (muted != _shownMuted)
            {
                ApplyMuted(muted);
            }
        }

        if (media && !_lastMedia)
        {
            // 媒体（重新）开始播放：只有从大隐藏恢复时才完整弹出。
            // 小隐藏/已显示状态下不自动弹出，避免播放中的短暂停顿/抖动让音量条规律性弹出
            _lastActiveUtc = DateTime.UtcNow;
            if (_state == OverlayState.BigHidden)
            {
                SetState(OverlayState.Full);
            }
        }
        else if (!media && _lastMedia)
        {
            // 媒体结束：以最后一次真正检测到音频活动的时间作为结束时间（抵消检测防抖延迟），
            // 保证"播放结束 5 秒后隐藏"
            long sinceMs = _monitor.MillisecondsSinceMediaActivity;
            if (sinceMs >= 0 && sinceMs < 60000)
            {
                var lastActivity = DateTime.UtcNow.AddMilliseconds(-sinceMs);
                if (lastActivity > _lastActiveUtc) _lastActiveUtc = lastActivity;
            }
        }
        _lastMedia = media;

        bool idle = (DateTime.UtcNow - _lastActiveUtc).TotalSeconds >= IdleSeconds;
        if (!idle) return;

        if (_state == OverlayState.Full)
        {
            SetState(media ? OverlayState.SmallHidden : OverlayState.BigHidden);
        }
        else if (_state == OverlayState.SmallHidden && !media)
        {
            SetState(OverlayState.BigHidden);
        }
    }

    private void SetState(OverlayState state)
    {
        if (_state == state) return;
        _state = state;

        switch (state)
        {
            case OverlayState.Full:
                _left.ShowFull();
                _right.ShowFull();
                LogService.Info("音量条完整显示");
                break;

            case OverlayState.SmallHidden:
                _left.ShowSmallHidden();
                _right.ShowSmallHidden();
                LogService.Info("音量条小隐藏（侧边半隐）");
                break;

            case OverlayState.BigHidden:
                _left.ShowBigHidden();
                _right.ShowBigHidden();
                LogService.Info("音量条大隐藏");
                break;
        }
    }

    private void OnVolumeChanged(double volume)
    {
        _lastActiveUtc = DateTime.UtcNow;
        ApplyVolume(volume);
        _monitor.SetVolume((float)volume);
    }

    private void ApplyVolume(double volume)
    {
        _shownVolume = volume;
        _left.SetVolume(volume);
        _right.SetVolume(volume);
    }

    private void ApplyMuted(bool muted)
    {
        _shownMuted = muted;
        _left.SetMuted(muted);
        _right.SetMuted(muted);
    }

    private void OnInteracted()
    {
        _lastActiveUtc = DateTime.UtcNow;
    }

    private void OnDragStateChanged(bool dragging)
    {
        _dragging = dragging;
        _lastActiveUtc = DateTime.UtcNow;
    }

    private void OnHideRequested()
    {
        _lastActiveUtc = DateTime.UtcNow;

        // 点击隐藏图标：媒体播放中进入小隐藏（保留侧边可唤醒），否则直接大隐藏
        SetState(_lastMedia ? OverlayState.SmallHidden : OverlayState.BigHidden);
    }

    private void OnRestoreRequested()
    {
        // 从侧边半隐处点击唤醒：完整显示并重新计时
        _lastActiveUtc = DateTime.UtcNow;
        SetState(OverlayState.Full);
    }

    private void OnMuteToggleRequested()
    {
        _lastActiveUtc = DateTime.UtcNow;
        bool muted = !_shownMuted;
        ApplyMuted(muted);
        _monitor.SetMuted(muted);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _timer.Stop();
        _timer.Tick -= OnTick;
        _left.Close();
        _right.Close();
        _monitor.Dispose();
    }
}

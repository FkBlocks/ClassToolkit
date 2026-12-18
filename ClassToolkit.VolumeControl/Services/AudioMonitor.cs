using ClassToolkit.Core.Services;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClassToolkit.VolumeControl.Services;

/// <summary>
/// 后台音频监控服务（专用 MTA 线程）：
/// 1. 枚举所有活动渲染端点上的音频会话，按“是否属于系统音效会话 + 会话是否处于播放状态 + 峰值是否非零”
///    判断是否存在媒体音频播放（视频/音乐/直播等所有走 WASAPI 的媒体场景）。
/// 2. 读写默认输出设备的系统主音量与静音状态，实时响应外部（快捷键、系统音量合成器）的变化。
/// </summary>
internal sealed class AudioMonitor : IDisposable
{
    private const uint SessionPollIntervalMs = 200;
    private const uint EndpointPollIntervalMs = 300;
    private const uint VolumeReadIntervalMs = 50;
    private const float PeakThreshold = 0.0001f;

    /// <summary>媒体停止防抖：音频峰值需持续归零达到该时长才判定为播放结束，避免短暂静音抖动导致状态反复切换。</summary>
    private const long MediaStopDebounceMs = 2500;

    private readonly object _sync = new();
    private readonly Thread _thread;
    private volatile bool _stop;

    private bool _isMediaPlaying;
    private float _volume = 1f;
    private bool _muted;
    private volatile bool _ready;
    private long _lastRawMediaMs;

    private float _pendingVolume;
    private bool _hasPendingVolume;
    private bool? _pendingMute;
    private bool _hasPendingMute;

    private string? _lastError;

    /// <summary>是否已完成首次音频端点读取（供界面启动时等待初始音量）。</summary>
    public bool IsReady => _ready;

    /// <summary>当前是否有媒体音频（非系统音效）正在播放（带停止防抖）。</summary>
    public bool IsMediaPlaying
    {
        get { lock (_sync) return _isMediaPlaying; }
    }

    /// <summary>距离最后一次检测到媒体音频活动（峰值非零）的毫秒数。</summary>
    public long MillisecondsSinceMediaActivity
    {
        get { lock (_sync) return Environment.TickCount64 - _lastRawMediaMs; }
    }

    /// <summary>默认输出设备的系统主音量（0~1）。</summary>
    public float Volume
    {
        get { lock (_sync) return _volume; }
    }

    /// <summary>默认输出设备是否静音。</summary>
    public bool Muted
    {
        get { lock (_sync) return _muted; }
    }

    public AudioMonitor()
    {
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "ClassToolkit.AudioMonitor"
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>请求把系统主音量设置为指定值（0~1），由监控线程应用到音频端点。</summary>
    public void SetVolume(float volume)
    {
        float v = Math.Clamp(volume, 0f, 1f);
        lock (_sync)
        {
            _pendingVolume = v;
            _hasPendingVolume = true;
        }
    }

    /// <summary>请求设置静音状态，由监控线程应用到音频端点。</summary>
    public void SetMuted(bool muted)
    {
        lock (_sync)
        {
            _pendingMute = muted;
            _hasPendingMute = true;
        }
    }

    public void Dispose()
    {
        _stop = true;
        if (_thread.IsAlive && Thread.CurrentThread != _thread)
        {
            try { _thread.Join(800); } catch { }
        }
    }

    private void Run()
    {
        IMMDeviceEnumerator? enumerator = null;
        IAudioEndpointVolume? endpointVolume = null;
        string? endpointId = null;

        var clock = Stopwatch.StartNew();
        long lastSessionPoll = -100000;
        long lastEndpointPoll = -100000;
        long lastVolumeRead = -100000;

        while (!_stop)
        {
            try
            {
                if (enumerator == null)
                {
                    enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                }

                long now = clock.ElapsedMilliseconds;

                if (now - lastSessionPoll >= SessionPollIntervalMs)
                {
                    lastSessionPoll = now;
                    SetMediaRaw(PollMediaPlaying(enumerator));
                }

                if (now - lastEndpointPoll >= EndpointPollIntervalMs)
                {
                    lastEndpointPoll = now;
                    RefreshDefaultEndpoint(enumerator, ref endpointVolume, ref endpointId);
                    _ready = true;
                }

                ApplyPending(endpointVolume);

                if (now - lastVolumeRead >= VolumeReadIntervalMs)
                {
                    lastVolumeRead = now;
                    ReadEndpointVolume(endpointVolume);
                }
            }
            catch (Exception ex)
            {
                ReportError(ex);
                ReleaseComObject(endpointVolume);
                endpointVolume = null;
                endpointId = null;
                ReleaseComObject(enumerator);
                enumerator = null;
                try { Thread.Sleep(500); } catch { }
            }

            try { Thread.Sleep(16); } catch { }
        }

        ReleaseComObject(endpointVolume);
        ReleaseComObject(enumerator);
    }

    /// <summary>
    /// 应用媒体检测结果（带停止防抖）：
    /// 检测到音频立即视为播放；音频峰值归零需持续 MediaStopDebounceMs 才视为结束，
    /// 避免连续播放中短暂静音/峰值抖动导致状态反复切换、音量条反复弹出。
    /// </summary>
    private void SetMediaRaw(bool rawPlaying)
    {
        bool changed = false;
        bool nowPlaying;
        lock (_sync)
        {
            long now = Environment.TickCount64;
            if (rawPlaying)
            {
                _lastRawMediaMs = now;
                if (!_isMediaPlaying)
                {
                    _isMediaPlaying = true;
                    changed = true;
                }
            }
            else if (_isMediaPlaying && now - _lastRawMediaMs >= MediaStopDebounceMs)
            {
                _isMediaPlaying = false;
                changed = true;
            }

            nowPlaying = _isMediaPlaying;
        }

        if (changed)
        {
            LogService.Info(nowPlaying ? "检测到媒体音频播放" : "媒体音频已停止播放");
        }
    }

    /// <summary>刷新默认输出设备（设备切换时重新获取 IAudioEndpointVolume）。</summary>
    private void RefreshDefaultEndpoint(IMMDeviceEnumerator enumerator, ref IAudioEndpointVolume? endpointVolume, ref string? endpointId)
    {
        IMMDevice? device = null;
        try
        {
            int hr = enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eConsole, out device);
            if (hr != 0 || device == null)
            {
                ReleaseComObject(endpointVolume);
                endpointVolume = null;
                endpointId = null;
                return;
            }

            device.GetId(out string id);
            if (endpointVolume == null || id != endpointId)
            {
                var iid = typeof(IAudioEndpointVolume).GUID;
                hr = device.Activate(ref iid, AudioConst.CLSCTX_ALL, IntPtr.Zero, out object? obj);
                if (hr == 0 && obj is IAudioEndpointVolume ep)
                {
                    ReleaseComObject(endpointVolume);
                    endpointVolume = ep;
                    endpointId = id;
                    LogService.Info("已连接默认输出设备");
                }
                else if (obj != null)
                {
                    ReleaseComObject(obj);
                }
            }
        }
        finally
        {
            ReleaseComObject(device);
        }
    }

    private void ReadEndpointVolume(IAudioEndpointVolume? endpointVolume)
    {
        if (endpointVolume == null) return;

        try
        {
            if (endpointVolume.GetMasterVolumeLevelScalar(out float volume) == 0)
            {
                lock (_sync) _volume = Math.Clamp(volume, 0f, 1f);
            }

            if (endpointVolume.GetMute(out bool muted) == 0)
            {
                lock (_sync) _muted = muted;
            }
        }
        catch (COMException)
        {
            // 设备失效时忽略，等待下一轮刷新
        }
    }

    private void ApplyPending(IAudioEndpointVolume? endpointVolume)
    {
        if (endpointVolume == null) return;

        float? volume = null;
        bool? muted = null;
        lock (_sync)
        {
            if (_hasPendingVolume)
            {
                volume = _pendingVolume;
                _hasPendingVolume = false;
            }
            if (_hasPendingMute)
            {
                muted = _pendingMute;
                _hasPendingMute = false;
            }
        }

        if (!volume.HasValue && !muted.HasValue) return;

        Guid context = Guid.Empty;
        try
        {
            if (volume.HasValue)
            {
                endpointVolume.SetMasterVolumeLevelScalar(volume.Value, ref context);
            }
            if (muted.HasValue)
            {
                endpointVolume.SetMute(muted.Value, ref context);
            }
        }
        catch (COMException ex)
        {
            ReportError(ex);
        }
    }

    /// <summary>枚举所有活动渲染端点上的音频会话，判断是否存在媒体音频播放。</summary>
    private static bool PollMediaPlaying(IMMDeviceEnumerator enumerator)
    {
        // 正在采集音频的进程（录音/直播/会议等）：它们的输出会话可能只是监听/环回回声
        // （例如 OBS 监听桌面音频或麦克风回放），不应算作媒体播放
        HashSet<uint> capturingPids = GetCapturingProcessIds(enumerator);

        IMMDeviceCollection? collection = null;
        try
        {
            if (enumerator.EnumAudioEndpoints(EDataFlow.eRender, AudioConst.DEVICE_STATE_ACTIVE, out collection) != 0 || collection == null)
            {
                return false;
            }

            if (collection.GetCount(out uint deviceCount) != 0 || deviceCount == 0)
            {
                return false;
            }

            for (uint d = 0; d < deviceCount; d++)
            {
                IMMDevice? device = null;
                object? managerObject = null;
                IAudioSessionEnumerator? sessions = null;
                try
                {
                    if (collection.Item(d, out device) != 0 || device == null) continue;

                    var managerIid = typeof(IAudioSessionManager2).GUID;
                    if (device.Activate(ref managerIid, AudioConst.CLSCTX_ALL, IntPtr.Zero, out managerObject) != 0 ||
                        managerObject is not IAudioSessionManager2 manager)
                    {
                        continue;
                    }

                    if (manager.GetSessionEnumerator(out sessions) != 0 || sessions == null) continue;
                    if (sessions.GetCount(out int count) != 0) continue;

                    for (int s = 0; s < count; s++)
                    {
                        IAudioSessionControl? control = null;
                        try
                        {
                            if (sessions.GetSession(s, out control) != 0 || control == null) continue;
                            if (IsPlayingMediaSession(control, capturingPids)) return true;
                        }
                        finally
                        {
                            ReleaseComObject(control);
                        }
                    }
                }
                finally
                {
                    ReleaseComObject(sessions);
                    ReleaseComObject(managerObject);
                    ReleaseComObject(device);
                }
            }
        }
        finally
        {
            ReleaseComObject(collection);
        }

        return false;
    }

    /// <summary>
    /// 判断单个音频会话是否为正在播放的媒体音频。
    /// 排除：系统音效会话、audiodg 环回声、正在采集音频的进程（监听/环回回声）。
    /// </summary>
    private static bool IsPlayingMediaSession(IAudioSessionControl control, HashSet<uint> capturingPids)
    {
        try
        {
            if (control.GetState(out AudioSessionState state) != 0 || state != AudioSessionState.Active)
            {
                return false;
            }

            if (control is IAudioSessionControl2 control2)
            {
                // 系统音效（通知音、音量调节提示音等）单独归在系统声音会话里，不算媒体音
                if (control2.IsSystemSoundsSession() == 0)
                {
                    return false;
                }

                if (control2.GetProcessId(out uint pid) == 0 && pid != 0)
                {
                    // audiodg 的会话是环回/捕获回放，不是媒体播放
                    string? processName = GetProcessName(pid);
                    if (string.Equals(processName, "audiodg", StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }

                    // 正在采集音频的进程（OBS、会议、录屏等）的输出会话是监听/回声，不算媒体
                    if (capturingPids.Contains(pid))
                    {
                        return false;
                    }
                }
            }

            // 会话处于 Active 但可能只是静音输出（暂停的播放器有时仍保持 Active），用峰值兜底
            if (control is IAudioMeterInformation meter && meter.GetPeakValue(out float peak) == 0)
            {
                return peak > PeakThreshold;
            }

            // 取不到峰值信息时按 Active 视为正在播放
            return true;
        }
        catch (COMException)
        {
            return false;
        }
    }

    private static string? GetProcessName(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>获取当前正在采集音频（存在活动采集会话）的进程 PID 集合。</summary>
    private static HashSet<uint> GetCapturingProcessIds(IMMDeviceEnumerator enumerator)
    {
        var pids = new HashSet<uint>();
        IMMDeviceCollection? collection = null;
        try
        {
            if (enumerator.EnumAudioEndpoints(EDataFlow.eCapture, AudioConst.DEVICE_STATE_ACTIVE, out collection) != 0 || collection == null)
            {
                return pids;
            }

            if (collection.GetCount(out uint deviceCount) != 0)
            {
                return pids;
            }

            for (uint d = 0; d < deviceCount; d++)
            {
                IMMDevice? device = null;
                object? managerObject = null;
                IAudioSessionEnumerator? sessions = null;
                try
                {
                    if (collection.Item(d, out device) != 0 || device == null) continue;

                    var managerIid = typeof(IAudioSessionManager2).GUID;
                    if (device.Activate(ref managerIid, AudioConst.CLSCTX_ALL, IntPtr.Zero, out managerObject) != 0 ||
                        managerObject is not IAudioSessionManager2 manager)
                    {
                        continue;
                    }

                    if (manager.GetSessionEnumerator(out sessions) != 0 || sessions == null) continue;
                    if (sessions.GetCount(out int count) != 0) continue;

                    for (int s = 0; s < count; s++)
                    {
                        IAudioSessionControl? control = null;
                        try
                        {
                            if (sessions.GetSession(s, out control) != 0 || control == null) continue;
                            if (control.GetState(out AudioSessionState state) != 0 || state != AudioSessionState.Active) continue;
                            if (control is IAudioSessionControl2 control2 &&
                                control2.GetProcessId(out uint pid) == 0 && pid != 0)
                            {
                                pids.Add(pid);
                            }
                        }
                        finally
                        {
                            ReleaseComObject(control);
                        }
                    }
                }
                finally
                {
                    ReleaseComObject(sessions);
                    ReleaseComObject(managerObject);
                    ReleaseComObject(device);
                }
            }
        }
        finally
        {
            ReleaseComObject(collection);
        }

        return pids;
    }

    private void ReportError(Exception ex)
    {
        string message = ex.Message;
        if (_lastError == message) return;
        _lastError = message;
        LogService.Warn("音频监控异常: " + message);
    }

    private static void ReleaseComObject(object? obj)
    {
        if (obj == null) return;
        try
        {
            Marshal.ReleaseComObject(obj);
        }
        catch
        {
            // 忽略
        }
    }
}

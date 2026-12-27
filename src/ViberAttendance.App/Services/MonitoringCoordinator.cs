using System.Globalization;
using System.IO;
using System.Text;
using ViberAttendance.App.ViewModels;
using ViberAttendance.Core.Attendance;
using ViberAttendance.Core.Configuration;
using ViberAttendance.Core.Contracts;
using ViberAttendance.Core.Models;
using ViberAttendance.Core.Sheets;

namespace ViberAttendance.App.Services;

public sealed record MonitoringUiSnapshot(
    ConnectionState ConnectionState,
    string ConnectionStatus,
    string MonitoringStatus,
    DateTimeOffset? CurrentCallStartTime,
    IReadOnlyList<ParticipantRowViewModel> Participants,
    bool IsDetecting);

public sealed class MonitoringCoordinator(
    AppSettings settings,
    IViberWindowLocator windowLocator,
    IUiAutomationParticipantDetector participantDetector,
    IAttendanceRepository attendanceRepository,
    IClock clock,
    IDiagnosticLogger logger,
    ISheetAttendanceSync? sheetSync = null) : IAsyncDisposable
{
    private static readonly TimeSpan DetectionTimeout = TimeSpan.FromSeconds(10);

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _scanGate = new(1, 1);
    private CancellationTokenSource? _monitoringCts;
    private Task? _monitoringTask;
    private ParticipantPresenceTracker? _tracker;
    private Guid? _currentCallId;
    private Guid? _lastCompletedCallId;
    private DateTimeOffset? _currentCallStartTime;
    private DateTimeOffset? _lastViberSeenAt;
    private DateTimeOffset? _lastParticipantListSeenAt;
    private DateTimeOffset? _callSignalLostAt;
    private long? _currentCallWindowHwnd;
    private int _sheetPushQueued;
    private IReadOnlyList<ParticipantPresenceSnapshot> _participants = [];
    private ConnectionState _connectionState = ConnectionState.ViberNotRunning;
    private string _connectionStatus = UserFacingStatuses.ViberNotRunning;
    private string _monitoringStatus = "未监控";
    private bool _isDetecting;
    private bool _loopRunning;

    public event EventHandler<MonitoringUiSnapshot>? SnapshotChanged;

    /// <summary>
    /// 窗口打开后可能先停在聊天页，挂断判断要比个人离线等得久，免得把同一场拆成两场。
    /// 时长仍按最后一次看到的时间结算。
    /// </summary>
    private TimeSpan CallEndGrace => TimeSpan.FromSeconds(Math.Max(settings.OfflineWaitSeconds, 60));

    public Guid? CurrentCallId => _currentCallId;
    public ConnectionState ConnectionState => _connectionState;
    public bool IsDetecting => _isDetecting;
    public bool IsLoopRunning => _loopRunning;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        var alreadyRunning = false;
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_monitoringTask is { IsCompleted: false })
            {
                alreadyRunning = true;
            }
            else
            {
                _monitoringCts?.Dispose();
                _monitoringCts = new CancellationTokenSource();
                _connectionState = ConnectionState.ViberNotRunning;
                _connectionStatus = UserFacingStatuses.ViberNotRunning;
                _monitoringStatus = "正在寻找 Viber";
                _loopRunning = true;
                PublishSnapshot(clock.UtcNow);
                _monitoringTask = RunLoopAsync(_monitoringCts.Token);
            }
        }
        finally
        {
            _lifecycleGate.Release();
        }

        if (alreadyRunning)
        {
            await DetectOnceAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RetryDetectionAsync(CancellationToken cancellationToken = default)
    {
        if (_monitoringTask is null or { IsCompleted: true })
        {
            await StartAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await DetectOnceAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(string reason = "ManualStop", CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _monitoringCts?.Cancel();
            if (_monitoringTask is not null)
            {
                try
                {
                    await _monitoringTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // Expected when the user stops monitoring.
                }
            }

            await CompleteCurrentCallAsync(reason, cancellationToken).ConfigureAwait(false);
            _monitoringStatus = "已暂停";
            _loopRunning = false;
            if (_connectionState is not ConnectionState.ViberNotRunning
                and not ConnectionState.DetectionTemporarilyFailed)
            {
                _connectionStatus = "本场记录已保存";
            }

            PublishSnapshot(clock.UtcNow);
        }
        finally
        {
            _monitoringTask = null;
            _monitoringCts?.Dispose();
            _monitoringCts = null;
            _lifecycleGate.Release();
        }
    }

    public async Task<string?> ExportCurrentAsync(CancellationToken cancellationToken = default)
    {
        var callId = _currentCallId ?? _lastCompletedCallId;
        if (callId is null)
        {
            return null;
        }

        return await ExportCallAsync(callId.Value, cancellationToken).ConfigureAwait(false);
    }

    public void Republish() => PublishSnapshot(clock.UtcNow);

    public async Task<string> ExportCallAsync(Guid callId, CancellationToken cancellationToken = default)
    {
        var rows = await attendanceRepository.GetCallIntervalsAsync(callId, cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(settings.ExportFolder);
        var path = Path.Combine(settings.ExportFolder, $"Viber在线记录-{DateTimeOffset.Now:yyyyMMdd-HHmmss}.csv");
        var codes = CustomNumberDirectory.Index(settings.SheetSync.CustomNumbers);
        var builder = new StringBuilder("姓名,自定义号码,内部编号,上线时间,下线时间,本段在线时长,状态\r\n");
        foreach (var row in rows)
        {
            builder.Append(EscapeCsv(row.DisplayName)).Append(',')
                .Append(EscapeCsv(CustomNumberDirectory.Find(codes, row.DisplayName, row.StableUiIdentity))).Append(',')
                .Append(EscapeCsv(row.StableUiIdentity ?? string.Empty)).Append(',')
                .Append(FormatLocalTime(row.OnlineAtUtc)).Append(',')
                .Append(FormatLocalTime(row.OfflineAtUtc)).Append(',')
                .Append(DurationText.Format(row.Duration)).Append(',')
                .Append(EscapeCsv(UserFacingStatuses.DescribeIntervalStatus(row.Status, row.OfflineAtUtc is not null)))
                .Append("\r\n");
        }

        await File.WriteAllTextAsync(path, builder.ToString(), new UTF8Encoding(true), cancellationToken)
            .ConfigureAwait(false);
        return path;
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    await DetectOnceAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                {
                    SetState(ConnectionState.DetectionTemporarilyFailed, "正在重试");
                    await logger.WriteAsync(
                        DiagnosticLogLevel.Error,
                        "monitoring.loop.failed",
                        "监控循环发生技术错误，将在下一轮重试。",
                        exception,
                        CancellationToken.None).ConfigureAwait(false);
                }

                await Task.Delay(GetAdaptiveDelay(_connectionState), cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Normal stop.
        }
        finally
        {
            _loopRunning = false;
            _isDetecting = false;
            PublishSnapshot(clock.UtcNow);
        }
    }

    private async Task DetectOnceAsync(CancellationToken cancellationToken)
    {
        if (!await _scanGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        _isDetecting = true;
        try
        {
            PublishSnapshot(clock.UtcNow);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(DetectionTimeout);
            await ScanOnceAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            await logger.WriteAsync(
                DiagnosticLogLevel.Warning,
                "monitoring.detect.timeout",
                "单次检测超时，将在下一轮重试。",
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
            ApplyTemporaryFailure();
            PublishSnapshot(clock.UtcNow);
        }
        catch (Exception exception)
        {
            await logger.WriteAsync(
                DiagnosticLogLevel.Error,
                "monitoring.detect.failed",
                "单次检测失败，将在下一轮重试。",
                exception,
                CancellationToken.None).ConfigureAwait(false);
            ApplyTemporaryFailure();
            PublishSnapshot(clock.UtcNow);
        }
        finally
        {
            _isDetecting = false;
            _scanGate.Release();
            PublishSnapshot(clock.UtcNow);
        }
    }

    private async Task ScanOnceAsync(CancellationToken cancellationToken)
    {
        var now = clock.UtcNow;
        var previous = _connectionState;
        var discovery = await windowLocator.FindAsync(cancellationToken).ConfigureAwait(false);

        if (discovery.ProcessCount == 0)
        {
            // 仅在确实没有进程时才未运行；短暂丢失不立即清掉已连接。
            if (_lastViberSeenAt is DateTimeOffset lastSeen &&
                now - lastSeen < TimeSpan.FromSeconds(settings.OfflineWaitSeconds) &&
                UserFacingStatuses.ImpliesViberRunning(previous))
            {
                SetState(ConnectionState.DetectionTemporarilyFailed, "正在重试");
            }
            else
            {
                SetState(ConnectionState.ViberNotRunning, "正在寻找 Viber");
            }

            PublishSnapshot(now);

            if (_currentCallId is not null &&
                _lastViberSeenAt is DateTimeOffset seen &&
                now - seen >= TimeSpan.FromSeconds(settings.OfflineWaitSeconds))
            {
                await CompleteCurrentCallAsync("ViberClosed", cancellationToken).ConfigureAwait(false);
                SetState(ConnectionState.ViberNotRunning, "正在寻找 Viber");
                PublishSnapshot(now);
            }

            return;
        }

        _lastViberSeenAt = now;

        if (!discovery.HasDiscoveredWindow)
        {
            SetState(ConnectionState.ViberProcessFound, "正在寻找窗口");
            PublishSnapshot(now);
            return;
        }

        var window = SelectWindow(discovery);

        if (window is null)
        {
            // 有进程且 AllWindows 表明存在窗口痕迹时，至少保持窗口已找到。
            SetState(
                discovery.AllWindows.Count > 0
                    ? ConnectionState.ViberWindowFound
                    : ConnectionState.ViberProcessFound,
                "正在寻找窗口");
            PublishSnapshot(now);
            return;
        }

        var minimized = window.IsMinimized;
        var hasCallSignal = HasLiveCallSignal(discovery, window);
        if (hasCallSignal)
        {
            _callSignalLostAt = null;
            if (discovery.CallWindow is { IsMinimized: false })
            {
                _currentCallWindowHwnd = discovery.CallWindow.Hwnd;
            }
        }

        if (minimized && _currentCallId is not null)
        {
            await ReadWhileMinimizedAsync(window, now, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!hasCallSignal)
        {
            windowLocator.RequestFullScan();
            if (_currentCallId is not null && !minimized)
            {
                _callSignalLostAt ??= now;
                if (now - _callSignalLostAt.Value >= CallEndGrace)
                {
                    await CompleteCurrentCallAsync("CallEnded", cancellationToken).ConfigureAwait(false);
                }
            }

            SetState(ConnectionState.CallNotDetected, "已连接");
            PublishSnapshot(now);
            return;
        }

        SetState(ConnectionState.CallDetected, "正在寻找参与者");
        PublishSnapshot(now);

        ParticipantDetectionResult detection;
        try
        {
            detection = await participantDetector.DetectAsync(window, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            windowLocator.RequestFullScan();
            await logger.WriteAsync(
                DiagnosticLogLevel.Warning,
                "monitoring.participant.read.failed",
                "参与者读取失败，保持已连接/已检测到通话。",
                exception,
                CancellationToken.None).ConfigureAwait(false);
            SetState(ConnectionState.ParticipantReadingFailed, "已连接");
            PublishSnapshot(now);
            return;
        }

        if (detection.IsUiAutomationAccessDenied || !detection.IsParticipantListFound || detection.Participants.Count == 0)
        {
            windowLocator.RequestFullScan();
        }

        if (detection.IsUiAutomationAccessDenied)
        {
            await logger.WriteAsync(
                DiagnosticLogLevel.Warning,
                "monitoring.uia.access.denied",
                "找到窗口但 UIA 因权限不足无法读取；保持已连接。",
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
            SetState(ConnectionState.ParticipantReadingFailed, "已连接");
            PublishSnapshot(now);
            return;
        }

        if (!detection.IsParticipantListFound)
        {
            await logger.WriteAsync(
                DiagnosticLogLevel.Information,
                "monitoring.participants.missing",
                "有通话但没有参与者名单。",
                cancellationToken: CancellationToken.None).ConfigureAwait(false);
            SetState(ConnectionState.ParticipantPanelNotFound, "正在寻找参与者");
            if (_currentCallId is not null &&
                _lastParticipantListSeenAt is DateTimeOffset listSeen &&
                now - listSeen >= CallEndGrace &&
                discovery.CallWindow is null &&
                window.CallSignalCount == 0)
            {
                await CompleteCurrentCallAsync("CallEnded", cancellationToken).ConfigureAwait(false);
            }

            PublishSnapshot(now);
            return;
        }

        if (detection.Participants.Count == 0)
        {
            // 参与者数量为 0 绝不能回退到未连接。
            SetState(ConnectionState.ParticipantReadingFailed, "正在读取参与者");
            PublishSnapshot(now);
            return;
        }

        _lastParticipantListSeenAt = now;
        SetState(ConnectionState.ParticipantPanelFound, "正在读取参与者");

        if (_currentCallId is null)
        {
            _currentCallStartTime = now;
            _currentCallWindowHwnd = window.Hwnd;
            _callSignalLostAt = null;
            _currentCallId = await attendanceRepository.StartCallAsync(
                now,
                "Viber在线记录",
                window.HandleHex,
                cancellationToken).ConfigureAwait(false);
            _tracker = new ParticipantPresenceTracker(
                _currentCallId.Value,
                settings.OnlineConfirmationCount,
                TimeSpan.FromSeconds(settings.OfflineWaitSeconds),
                TimeSpan.FromSeconds(5));
            sheetSync?.Watch(_currentCallId.Value);
        }

        var resolved = await ResolveAsync(detection.Participants, cancellationToken).ConfigureAwait(false);
        await ApplyObservationsAsync(resolved, now, cancellationToken).ConfigureAwait(false);
        SetState(ConnectionState.Monitoring, "正在监控");
        PublishSnapshot(now);
    }

    private async Task<IReadOnlyList<ResolvedParticipantObservation>> ResolveAsync(
        IReadOnlyList<ParticipantObservation> observations,
        CancellationToken cancellationToken)
    {
        var resolved = new List<ResolvedParticipantObservation>(observations.Count);
        foreach (var observation in observations)
        {
            var identity = await attendanceRepository.ResolveMemberAsync(observation, cancellationToken)
                .ConfigureAwait(false);
            resolved.Add(new ResolvedParticipantObservation(
                identity.MemberId,
                identity.DisplayName,
                observation.Source,
                observation.Confidence,
                observation.ObservedAtUtc,
                observation.StableUiIdentity));
        }

        return resolved;
    }

    private async Task ReadWhileMinimizedAsync(
        ViberWindowCandidate window,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        ParticipantDetectionResult? detection;
        try
        {
            detection = await participantDetector.DetectAsync(window, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            detection = null;
        }

        if (detection is { IsUiAutomationAccessDenied: false, IsParticipantListFound: true, Participants.Count: > 0 })
        {
            _lastParticipantListSeenAt = now;
            var resolved = await ResolveAsync(detection.Participants, cancellationToken).ConfigureAwait(false);
            await ApplyObservationsAsync(resolved, now, cancellationToken).ConfigureAwait(false);
            SetState(ConnectionState.Monitoring, "正在监控（Viber 已最小化）");
        }
        else if (_tracker is not null)
        {
            windowLocator.RequestFullScan();
            _participants = _tracker.Hold(now).Participants;
            SetState(ConnectionState.Monitoring, "Viber 最小化后读不到名单，打开 Viber 窗口后自动核对");
        }

        PublishSnapshot(now);
    }

    private ViberWindowCandidate? SelectWindow(ViberWindowDiscoveryResult discovery)
    {
        if (discovery.CallWindow is { IsMinimized: false } active)
        {
            return active;
        }

        if (_currentCallWindowHwnd is long callHwnd)
        {
            var remembered = discovery.AllWindows.FirstOrDefault(candidate =>
                candidate.Hwnd == callHwnd &&
                candidate.IsWindow &&
                !candidate.IsChildWindow &&
                candidate.IsMinimized);
            if (remembered is not null)
            {
                return remembered;
            }
        }

        return discovery.CallWindow ?? discovery.MainWindow ??
            (discovery.Candidates.Count > 0 ? discovery.Candidates[0] : null) ??
            discovery.AllWindows.FirstOrDefault(candidate =>
                candidate.IsWindow &&
                !candidate.IsChildWindow &&
                candidate.Width > 0 &&
                candidate.Height > 0 &&
                (candidate.IsVisible || candidate.IsMinimized));
    }

    private static bool HasLiveCallSignal(ViberWindowDiscoveryResult discovery, ViberWindowCandidate window) =>
        discovery.CallWindow?.Hwnd == window.Hwnd || window.CallSignalCount > 0;

    private async Task ApplyObservationsAsync(
        IReadOnlyList<ResolvedParticipantObservation> resolved,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (_tracker is null || _currentCallId is null)
        {
            return;
        }

        var update = _tracker.Apply(resolved, now);
        await PersistUpdateAsync(update, cancellationToken).ConfigureAwait(false);
        _participants = update.Participants;
        if (update.ChangedParticipants.Any(participant =>
                participant.State is MemberPresenceState.Online or MemberPresenceState.Offline))
        {
            QueueSheetPush(_currentCallId.Value);
        }
    }

    private void QueueSheetPush(Guid callId)
    {
        if (sheetSync is null || Interlocked.Exchange(ref _sheetPushQueued, 1) == 1)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            Interlocked.Exchange(ref _sheetPushQueued, 0);
            await PushSheetAsync(callId, CancellationToken.None).ConfigureAwait(false);
        });
    }

    private void ApplyTemporaryFailure()
    {
        if (UserFacingStatuses.ImpliesViberRunning(_connectionState))
        {
            _connectionStatus = UserFacingStatuses.DetectionTemporarilyFailed;
            _connectionState = ConnectionState.DetectionTemporarilyFailed;
            return;
        }

        SetState(ConnectionState.DetectionTemporarilyFailed, _monitoringStatus);
    }

    private void SetState(ConnectionState state, string monitoringStatus)
    {
        _connectionState = state;
        _connectionStatus = UserFacingStatuses.GetConnectionStatus(state);
        _monitoringStatus = monitoringStatus;
    }

    private TimeSpan GetAdaptiveDelay(ConnectionState state) => state switch
    {
        ConnectionState.ViberNotRunning => TimeSpan.FromSeconds(3),
        ConnectionState.ViberProcessFound => TimeSpan.FromSeconds(2),
        ConnectionState.ViberWindowFound => TimeSpan.FromSeconds(2),
        ConnectionState.CallNotDetected => TimeSpan.FromSeconds(2),
        ConnectionState.DetectionTemporarilyFailed => TimeSpan.FromSeconds(2),
        ConnectionState.ParticipantReadingFailed => TimeSpan.FromSeconds(2),
        ConnectionState.CallDetected => TimeSpan.FromSeconds(2),
        ConnectionState.ParticipantPanelNotFound => TimeSpan.FromSeconds(2),
        ConnectionState.ParticipantPanelFound => TimeSpan.FromSeconds(2),
        ConnectionState.Monitoring => TimeSpan.FromSeconds(Math.Clamp(settings.FastScanSeconds, 1, 30)),
        _ => TimeSpan.FromSeconds(2)
    };

    private async Task CompleteCurrentCallAsync(string reason, CancellationToken cancellationToken)
    {
        if (_currentCallId is not Guid callId || _tracker is null)
        {
            return;
        }

        var now = clock.UtcNow;
        var update = reason == "ManualStop"
            ? _tracker.Stop(now)
            : _tracker.StopAtLastConfirmation(now);
        await PersistUpdateAsync(update, CancellationToken.None).ConfigureAwait(false);
        await attendanceRepository.EndCallAsync(callId, now, reason, CancellationToken.None).ConfigureAwait(false);
        await attendanceRepository.FlushAsync(CancellationToken.None).ConfigureAwait(false);
        sheetSync?.Unwatch();
        _lastCompletedCallId = callId;
        _participants = update.Participants;
        _tracker = null;
        _currentCallId = null;
        _currentCallStartTime = null;
        _currentCallWindowHwnd = null;
        _callSignalLostAt = null;

        if (reason == "ManualStop")
        {
            await PushSheetAsync(callId, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            _ = Task.Run(() => PushSheetAsync(callId, CancellationToken.None), CancellationToken.None);
        }
    }

    private async Task PushSheetAsync(Guid callId, CancellationToken cancellationToken)
    {
        if (sheetSync is null)
        {
            return;
        }

        try
        {
            await sheetSync.PushCallAsync(callId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            await logger.WriteAsync(
                DiagnosticLogLevel.Warning,
                "sheet.sync.failed",
                "谷歌表格写入失败。",
                exception,
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task PersistUpdateAsync(PresenceTrackingUpdate update, CancellationToken cancellationToken)
    {
        foreach (var participant in update.ChangedParticipants.Concat(update.HeartbeatParticipants)
                     .DistinctBy(participant => participant.IntervalId))
        {
            await attendanceRepository.SaveIntervalAsync(participant, cancellationToken).ConfigureAwait(false);
        }
    }

    private void PublishSnapshot(DateTimeOffset now)
    {
        var codes = CustomNumberDirectory.Index(settings.SheetSync.CustomNumbers);
        var rows = _participants
            .OrderBy(participant => participant.State == MemberPresenceState.Offline)
            .ThenBy(participant => participant.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .ThenByDescending(participant => participant.OnlineAtUtc)
            .Select(participant => ToRow(participant, now, codes))
            .ToArray();
        SnapshotChanged?.Invoke(this, new MonitoringUiSnapshot(
            _connectionState,
            _connectionStatus,
            _monitoringStatus,
            _currentCallStartTime,
            rows,
            _isDetecting));
    }

    private static ParticipantRowViewModel ToRow(
        ParticipantPresenceSnapshot participant,
        DateTimeOffset now,
        CustomNumberIndex codes)
    {
        var stateText = participant.State switch
        {
            _ when participant.IsUnverified => "待核对",
            MemberPresenceState.Online => "在线",
            MemberPresenceState.Offline => "已离线",
            _ => "确认中"
        };
        var currentDuration = participant.OnlineAtUtc is DateTimeOffset onlineAt
            ? (participant.OfflineAtUtc ?? now) - onlineAt
            : TimeSpan.Zero;
        if (currentDuration < TimeSpan.Zero)
        {
            currentDuration = TimeSpan.Zero;
        }

        var grown = currentDuration - participant.CurrentDuration;
        if (grown < TimeSpan.Zero)
        {
            grown = TimeSpan.Zero;
        }

        return new ParticipantRowViewModel(
            participant.MemberId,
            participant.DisplayName,
            string.IsNullOrWhiteSpace(participant.StableUiIdentity) ? "—" : participant.StableUiIdentity,
            FormatLocalTime(participant.OnlineAtUtc),
            FormatLocalTime(participant.OfflineAtUtc),
            participant.State is MemberPresenceState.Online or MemberPresenceState.CandidateOffline,
            FormatDuration(currentDuration),
            FormatDuration(participant.TotalDuration + grown),
            stateText,
            CustomNumberDirectory.Find(codes, participant.DisplayName, participant.StableUiIdentity));
    }

    private static string FormatLocalTime(DateTimeOffset? value) =>
        value?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.CurrentCulture) ?? "—";

    private static string FormatDuration(TimeSpan value) => DurationText.Format(value);

    private static string EscapeCsv(string value)
    {
        if (value.Length > 0 && value[0] is '=' or '@' or '\t' or '\r')
        {
            value = "'" + value;
        }

        return value.ContainsAny([',', '"', '\r', '\n'])
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync("ApplicationExit").ConfigureAwait(false);
        _lifecycleGate.Dispose();
        _scanGate.Dispose();
    }
}

internal static class StringSearchExtensions
{
    internal static bool ContainsAny(this string value, IEnumerable<char> characters) =>
        characters.Any(value.Contains);
}

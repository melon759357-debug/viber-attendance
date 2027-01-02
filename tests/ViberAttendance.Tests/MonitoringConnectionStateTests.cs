using ViberAttendance.App.Services;
using ViberAttendance.App.ViewModels;
using ViberAttendance.Core.Configuration;
using ViberAttendance.Core.Contracts;
using ViberAttendance.Core.Models;

namespace ViberAttendance.Tests;

public sealed class MonitoringConnectionStateTests
{
    [Fact]
    public async Task WhenViberNotRunningStateIsViberNotRunning()
    {
        var locator = new FakeWindowLocator(new ViberWindowDiscoveryResult(0, 0, 0, [], [], [], null, null));
        await using var coordinator = CreateCoordinator(locator);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.ConnectionState == ConnectionState.ViberNotRunning);

        Assert.Equal(ConnectionState.ViberNotRunning, coordinator.ConnectionState);
        Assert.Equal(UserFacingStatuses.ViberNotRunning, UserFacingStatuses.GetConnectionStatus(coordinator.ConnectionState));
    }

    [Fact]
    public async Task WhenProcessFoundDoesNotShowNotConnected()
    {
        var process = new ViberProcessInfo(1, "Viber", @"C:\Viber\Viber.exe", "Viber", "Viber", 0, "", ["ProcessName"]);
        var locator = new FakeWindowLocator(new ViberWindowDiscoveryResult(1, 0, 0, [process], [], [], null, null));
        await using var coordinator = CreateCoordinator(locator);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.ConnectionState == ConnectionState.ViberProcessFound);

        Assert.NotEqual(UserFacingStatuses.ViberNotRunning, UserFacingStatuses.GetConnectionStatus(coordinator.ConnectionState));
        Assert.Equal(UserFacingStatuses.ViberProcessFound, UserFacingStatuses.GetConnectionStatus(coordinator.ConnectionState));
    }

    [Fact]
    public async Task WhenWindowFoundWithoutCallShowsConnectedNoCall()
    {
        var process = new ViberProcessInfo(1, "Viber", @"C:\Viber\Viber.exe", "Viber", "Viber", 0, "Viber", ["ProcessName"]);
        var window = CreateWindow(10, callSignals: 0);
        var locator = new FakeWindowLocator(new ViberWindowDiscoveryResult(
            1, 1, 1, [process], [window], [window], window, null));
        await using var coordinator = CreateCoordinator(locator);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.ConnectionState == ConnectionState.CallNotDetected);

        Assert.Equal(UserFacingStatuses.CallNotDetected, UserFacingStatuses.GetConnectionStatus(coordinator.ConnectionState));
        Assert.Contains("已连接", UserFacingStatuses.GetConnectionStatus(coordinator.ConnectionState), StringComparison.Ordinal);
        Assert.NotEqual(ConnectionState.ViberNotRunning, coordinator.ConnectionState);
    }

    [Fact]
    public async Task WhenCallWithoutParticipantsIsParticipantPanelNotFound()
    {
        var process = new ViberProcessInfo(1, "Viber", @"C:\Viber\Viber.exe", "Viber", "Viber", 0, "Viber", ["ProcessName"]);
        var window = CreateWindow(10, callSignals: 3);
        var locator = new FakeWindowLocator(new ViberWindowDiscoveryResult(
            1, 1, 1, [process], [window], [window], window, window));
        var detector = new FakeParticipantDetector(new ParticipantDetectionResult(false, []));
        await using var coordinator = CreateCoordinator(locator, detector);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.ConnectionState == ConnectionState.ParticipantPanelNotFound);

        Assert.Equal(ConnectionState.ParticipantPanelNotFound, coordinator.ConnectionState);
        Assert.NotEqual(ConnectionState.ViberNotRunning, coordinator.ConnectionState);
    }

    [Fact]
    public async Task WhenUiaAccessDeniedKeepsConnected()
    {
        var process = new ViberProcessInfo(1, "Viber", @"C:\Viber\Viber.exe", "Viber", "Viber", 0, "Viber", ["ProcessName"]);
        var window = CreateWindow(10, callSignals: 3);
        var locator = new FakeWindowLocator(new ViberWindowDiscoveryResult(
            1, 1, 1, [process], [window], [window], window, window));
        var detector = new FakeParticipantDetector(new ParticipantDetectionResult(false, [], IsUiAutomationAccessDenied: true));
        await using var coordinator = CreateCoordinator(locator, detector);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.ConnectionState == ConnectionState.ParticipantReadingFailed);

        Assert.Equal(ConnectionState.ParticipantReadingFailed, coordinator.ConnectionState);
        Assert.NotEqual(ConnectionState.ViberNotRunning, coordinator.ConnectionState);
    }

    [Fact]
    public async Task EmptyParticipantListDoesNotBecomeNotRunning()
    {
        var process = new ViberProcessInfo(1, "Viber", @"C:\Viber\Viber.exe", "Viber", "Viber", 0, "Viber", ["ProcessName"]);
        var window = CreateWindow(10, callSignals: 3);
        var locator = new FakeWindowLocator(new ViberWindowDiscoveryResult(
            1, 1, 1, [process], [window], [window], window, window));
        var detector = new FakeParticipantDetector(new ParticipantDetectionResult(true, []));
        await using var coordinator = CreateCoordinator(locator, detector);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.ConnectionState == ConnectionState.ParticipantReadingFailed);

        Assert.NotEqual(ConnectionState.ViberNotRunning, coordinator.ConnectionState);
    }

    [Fact]
    public async Task DetectionExceptionRestoresIsDetectingFalseAndKeepsRetryable()
    {
        var locator = new ThrowingWindowLocator();
        await using var coordinator = CreateCoordinator(locator);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.ConnectionState == ConnectionState.DetectionTemporarilyFailed);
        await WaitForAsync(() => !coordinator.IsDetecting);

        Assert.False(coordinator.IsDetecting);
    }

    [Fact]
    public async Task SingleFailureDoesNotClearPreviousConnectedStateImmediately()
    {
        var process = new ViberProcessInfo(1, "Viber", @"C:\Viber\Viber.exe", "Viber", "Viber", 0, "Viber", ["ProcessName"]);
        var window = CreateWindow(10, callSignals: 0);
        var locator = new SequenceWindowLocator(
            new ViberWindowDiscoveryResult(1, 1, 1, [process], [window], [window], window, null),
            new ViberWindowDiscoveryResult(0, 0, 0, [], [], [], null, null));
        await using var coordinator = CreateCoordinator(locator);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.ConnectionState == ConnectionState.CallNotDetected);
        await coordinator.RetryDetectionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() =>
            coordinator.ConnectionState is ConnectionState.DetectionTemporarilyFailed
                or ConnectionState.CallNotDetected
                or ConnectionState.ViberNotRunning);

        Assert.NotEqual(ConnectionState.ViberNotRunning, coordinator.ConnectionState);
    }

    [Fact]
    public async Task AutoLoopConnectsAfterViberAppears()
    {
        var process = new ViberProcessInfo(1, "Viber", @"C:\Viber\Viber.exe", "Viber", "Viber", 0, "Viber", ["ProcessName"]);
        var window = CreateWindow(10, callSignals: 0);
        var locator = new SequenceWindowLocator(
            new ViberWindowDiscoveryResult(0, 0, 0, [], [], [], null, null),
            new ViberWindowDiscoveryResult(1, 1, 1, [process], [window], [window], window, null));
        await using var coordinator = CreateCoordinator(locator);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.ConnectionState == ConnectionState.ViberNotRunning);
        await WaitForAsync(() => coordinator.ConnectionState == ConnectionState.CallNotDetected, TimeSpan.FromSeconds(8));

        Assert.Equal(ConnectionState.CallNotDetected, coordinator.ConnectionState);
    }

    [Fact]
    public async Task ConcurrentRetryDoesNotRunInParallel()
    {
        var locator = new SlowWindowLocator(TimeSpan.FromMilliseconds(500));
        await using var coordinator = CreateCoordinator(locator);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => locator.CallCount >= 1);

        var first = coordinator.RetryDetectionAsync(cancellationToken: TestContext.Current.CancellationToken);
        var second = coordinator.RetryDetectionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await Task.WhenAll(first, second);
        await WaitForAsync(() => !coordinator.IsDetecting);

        Assert.Equal(1, locator.MaxConcurrency);
    }

    [Fact]
    public async Task DetectionExceptionRetryCommandRemainsExecutable()
    {
        var locator = new ThrowingWindowLocator();
        await using var coordinator = CreateCoordinator(locator);
        var viewModel = new MainViewModel(coordinator, new FakeConfirmationDialog());

        await viewModel.RetryDetectionCommand.ExecuteAsyncIfPossible();
        await WaitForAsync(() => !viewModel.IsDetecting && coordinator.ConnectionState == ConnectionState.DetectionTemporarilyFailed);

        Assert.True(viewModel.RetryDetectionCommand.CanExecute(null));
    }

    [Fact]
    public void RetryDetectionCommandCanExecuteWhenNotDetecting()
    {
        var locator = new FakeWindowLocator(new ViberWindowDiscoveryResult(0, 0, 0, [], [], [], null, null));
        var coordinator = CreateCoordinator(locator);
        var viewModel = new MainViewModel(coordinator, new FakeConfirmationDialog());

        Assert.True(viewModel.RetryDetectionCommand.CanExecute(null));
    }

    [Fact]
    public void FullDiagnosticFileNameUsesExpectedPrefix()
    {
        var name = FullDiagnosticFileNames.CreateJsonFileName(new DateTimeOffset(2026, 7, 18, 1, 2, 3, TimeSpan.Zero));
        Assert.Equal("viber-full-diagnostic-20260718-010203.json", name);
    }

    [Fact]
    public async Task MissingCallSignalEndsOnlyAfterTheWait()
    {
        var clock = new FakeClock();
        var process = new ViberProcessInfo(1, "Viber", @"C:\Viber\Viber.exe", "Viber", "Viber", 0, "Viber", ["ProcessName"]);
        var call = CreateWindow(10, callSignals: 3);
        ViberWindowDiscoveryResult current = new(1, 1, 1, [process], [call], [call], call, call);
        var locator = new MutableWindowLocator(() => current);
        var detector = new CountingDetector(new ParticipantDetectionResult(
            true,
            [new ParticipantObservation("甲", "id", null, DetectionSource.UiAutomation, 0.9, clock.UtcNow)]));
        await using var coordinator = CreateCoordinator(locator, detector, clock, fastScanSeconds: 30);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.CurrentCallId is not null);

        var quiet = call with { CallSignalCount = 0, CandidateType = ViberWindowCandidateType.MainWindow };
        current = new ViberWindowDiscoveryResult(1, 1, 1, [process], [quiet], [quiet], quiet, null);
        await coordinator.RetryDetectionAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(coordinator.CurrentCallId);

        clock.UtcNow = clock.UtcNow.AddSeconds(30);
        await coordinator.RetryDetectionAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(coordinator.CurrentCallId);

        clock.UtcNow = clock.UtcNow.AddSeconds(31);
        await coordinator.RetryDetectionAsync(cancellationToken: TestContext.Current.CancellationToken);
        Assert.Null(coordinator.CurrentCallId);
    }

    [Fact]
    public async Task CallStartingAfterIdleCanBeDetectedMinimized()
    {
        var clock = new FakeClock();
        var process = new ViberProcessInfo(1, "Viber", @"C:\Viber\Viber.exe", "Viber", "Viber", 0, "Viber", ["ProcessName"]);
        var call = CreateWindow(10, callSignals: 3) with { IsMinimized = true };
        var chat = CreateWindow(20, callSignals: 0);
        ViberWindowDiscoveryResult current = new(1, 1, 1, [process], [chat], [chat], chat, null);
        var locator = new MutableWindowLocator(() => current);
        var detector = new CountingDetector(new ParticipantDetectionResult(
            true,
            [new ParticipantObservation("甲", "id", null, DetectionSource.UiAutomation, 0.9, clock.UtcNow)]));
        await using var coordinator = CreateCoordinator(locator, detector, clock, fastScanSeconds: 30);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => !coordinator.IsDetecting);
        Assert.Null(coordinator.CurrentCallId);
        current = new(1, 2, 1, [process], [chat, call], [chat, call], chat, call);
        await coordinator.RetryDetectionAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.CurrentCallId is not null);
    }

    [Fact]
    public async Task MinimizedCallKeepsReadingTheRosterWhenViberExposesIt()
    {
        var clock = new FakeClock();
        var process = new ViberProcessInfo(1, "Viber", @"C:\Viber\Viber.exe", "Viber", "Viber", 0, "Viber", ["ProcessName"]);
        var call = CreateWindow(10, callSignals: 3);
        ViberWindowDiscoveryResult current = new(1, 1, 1, [process], [call], [call], call, call);
        var locator = new MutableWindowLocator(() => current);
        var detector = new CountingDetector(new ParticipantDetectionResult(
            true,
            [new ParticipantObservation("甲", "id", null, DetectionSource.UiAutomation, 0.9, clock.UtcNow)]));
        await using var coordinator = CreateCoordinator(locator, detector, clock, fastScanSeconds: 30);

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.CurrentCallId is not null);
        var readsBeforeMinimize = detector.Calls;

        var chat = CreateWindow(20, callSignals: 0);
        var minimized = call with { IsMinimized = true, CallSignalCount = 0, CandidateType = ViberWindowCandidateType.MainWindow };
        current = new ViberWindowDiscoveryResult(1, 2, 1, [process], [chat, minimized], [chat, minimized], chat, null);
        clock.UtcNow = clock.UtcNow.AddSeconds(30);
        await coordinator.RetryDetectionAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.NotNull(coordinator.CurrentCallId);
        Assert.True(detector.Calls > readsBeforeMinimize);
    }

    [Fact]
    public async Task UnreadableMinimizedCallMarksPeopleUnverifiedAndRestoreContinuesTheCall()
    {
        var clock = new FakeClock();
        var process = new ViberProcessInfo(1, "Viber", @"C:\Viber\Viber.exe", "Viber", "Viber", 0, "Viber", ["ProcessName"]);
        var call = CreateWindow(10, callSignals: 3);
        ViberWindowDiscoveryResult current = new(1, 1, 1, [process], [call], [call], call, call);
        var locator = new MutableWindowLocator(() => current);
        var person = new ParticipantDetectionResult(
            true,
            [new ParticipantObservation("甲", "id", null, DetectionSource.UiAutomation, 0.9, clock.UtcNow)]);
        var detector = new SwitchableDetector(person);
        await using var coordinator = CreateCoordinator(locator, detector, clock, fastScanSeconds: 30);
        MonitoringUiSnapshot? last = null;
        coordinator.SnapshotChanged += (_, snapshot) => last = snapshot;

        await coordinator.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
        await WaitForAsync(() => coordinator.CurrentCallId is not null);
        clock.UtcNow = clock.UtcNow.AddSeconds(2);
        await coordinator.RetryDetectionAsync(cancellationToken: TestContext.Current.CancellationToken);
        var callId = coordinator.CurrentCallId;

        var minimized = call with { IsMinimized = true, CallSignalCount = 0, CandidateType = ViberWindowCandidateType.MainWindow };
        current = new ViberWindowDiscoveryResult(1, 1, 1, [process], [minimized], [minimized], null, null);
        detector.Result = new ParticipantDetectionResult(false, []);
        clock.UtcNow = clock.UtcNow.AddMinutes(5);
        await coordinator.RetryDetectionAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(callId, coordinator.CurrentCallId);
        Assert.Equal("待核对", Assert.Single(last!.Participants).StatusText);

        current = new ViberWindowDiscoveryResult(1, 1, 1, [process], [call], [call], call, call);
        detector.Result = person;
        clock.UtcNow = clock.UtcNow.AddSeconds(2);
        await coordinator.RetryDetectionAsync(cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal(callId, coordinator.CurrentCallId);
        Assert.Equal("在线", Assert.Single(last!.Participants).StatusText);
    }

    [Fact]
    public async Task SheetSyncCanRestartAndShutDownWithPendingTimer()
    {
        var settings = new AppSettings();
        settings.SheetSync.Enabled = true;
        settings.SheetSync.DetailEnabled = true;
        using var client = new LinkSheetGridClient();
        var sync = new SheetAttendanceSync(settings, new FakeAttendanceRepository(),
            client, new FakeLogger(), new FakeClock(), null!);
        sync.Watch(Guid.NewGuid());
        sync.Unwatch();
        sync.Watch(Guid.NewGuid());
        await sync.PushCallAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);
        await sync.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await sync.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => sync.Watch(Guid.NewGuid()));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            sync.PushCallAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
    }

    private static MonitoringCoordinator CreateCoordinator(
        IViberWindowLocator locator,
        IUiAutomationParticipantDetector? detector = null,
        FakeClock? clock = null,
        int fastScanSeconds = 1)
    {
        var settings = new AppSettings
        {
            FastScanSeconds = fastScanSeconds,
            OfflineWaitSeconds = 5,
            ExportFolder = Path.Combine(Path.GetTempPath(), "ViberAttendance.Tests", Guid.NewGuid().ToString("N"))
        };
        return new MonitoringCoordinator(
            settings,
            locator,
            detector ?? new FakeParticipantDetector(new ParticipantDetectionResult(false, [])),
            new FakeAttendanceRepository(),
            clock ?? new FakeClock(),
            new FakeLogger());
    }

    private static ViberWindowCandidate CreateWindow(long hwnd, int callSignals) =>
        new(
            hwnd,
            1,
            "Viber",
            "Viber",
            "Qt5152QWindowIcon",
            true,
            true,
            false,
            false,
            false,
            false,
            false,
            1000,
            700,
            new PixelRect(0, 0, 1000, 700),
            1000,
            700,
            true,
            "Viber",
            "Qt5152QWindowIcon",
            "ControlType.Window",
            (int)hwnd,
            10,
            2,
            callSignals,
            false,
            callSignals > 0 ? ViberWindowCandidateType.CallWindow : ViberWindowCandidateType.MainWindow,
            50,
            ViberWindowRejectionReasons.Accepted);

    private static async Task WaitForAsync(Func<bool> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(5));
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.True(condition(), "Condition was not met before timeout.");
    }

    private sealed class MutableWindowLocator(Func<ViberWindowDiscoveryResult> current) : IViberWindowLocator
    {
        public Task<ViberWindowDiscoveryResult> FindAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(current());
    }

    private sealed class CountingDetector(ParticipantDetectionResult result) : IUiAutomationParticipantDetector
    {
        public int Calls { get; private set; }

        public Task<ParticipantDetectionResult> DetectAsync(
            ViberWindowCandidate window,
            CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    private sealed class SwitchableDetector(ParticipantDetectionResult result) : IUiAutomationParticipantDetector
    {
        public ParticipantDetectionResult Result { get; set; } = result;

        public Task<ParticipantDetectionResult> DetectAsync(
            ViberWindowCandidate window,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Result);
    }

    private sealed class FakeWindowLocator(ViberWindowDiscoveryResult result) : IViberWindowLocator
    {
        public Task<ViberWindowDiscoveryResult> FindAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    private sealed class SequenceWindowLocator(params ViberWindowDiscoveryResult[] results) : IViberWindowLocator
    {
        private int _index;

        public Task<ViberWindowDiscoveryResult> FindAsync(CancellationToken cancellationToken = default)
        {
            var result = results[Math.Min(_index, results.Length - 1)];
            _index++;
            return Task.FromResult(result);
        }
    }

    private sealed class SlowWindowLocator(TimeSpan delay) : IViberWindowLocator
    {
        private int _inFlight;

        public int CallCount { get; private set; }
        public int MaxConcurrency { get; private set; }

        public async Task<ViberWindowDiscoveryResult> FindAsync(CancellationToken cancellationToken = default)
        {
            var current = Interlocked.Increment(ref _inFlight);
            MaxConcurrency = Math.Max(MaxConcurrency, current);
            CallCount++;
            try
            {
                await Task.Delay(delay, cancellationToken);
                return new ViberWindowDiscoveryResult(0, 0, 0, [], [], [], null, null);
            }
            finally
            {
                Interlocked.Decrement(ref _inFlight);
            }
        }
    }

    private sealed class ThrowingWindowLocator : IViberWindowLocator
    {
        public Task<ViberWindowDiscoveryResult> FindAsync(CancellationToken cancellationToken = default) =>
            Task.FromException<ViberWindowDiscoveryResult>(new InvalidOperationException("boom"));
    }

    private sealed class FakeParticipantDetector(ParticipantDetectionResult result) : IUiAutomationParticipantDetector
    {
        public Task<ParticipantDetectionResult> DetectAsync(
            ViberWindowCandidate window,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(result);
    }

    internal sealed class FakeAttendanceRepository : IAttendanceRepository
    {
        public Task<Guid> StartCallAsync(DateTimeOffset startedAtUtc, string title, string viberWindowIdentity, CancellationToken cancellationToken = default) =>
            Task.FromResult(Guid.NewGuid());

        private readonly Dictionary<string, Guid> _members = new(StringComparer.Ordinal);

        public Task<ParticipantIdentity> ResolveMemberAsync(ParticipantObservation observation, CancellationToken cancellationToken = default)
        {
            var key = observation.StableUiIdentity ?? observation.RawDisplayName;
            var isNew = !_members.TryGetValue(key, out var memberId);
            if (isNew)
            {
                memberId = Guid.NewGuid();
                _members[key] = memberId;
            }

            return Task.FromResult(new ParticipantIdentity(memberId, observation.RawDisplayName, isNew));
        }

        public Task SaveIntervalAsync(ParticipantPresenceSnapshot participant, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task EndCallAsync(Guid callId, DateTimeOffset endedAtUtc, string reason, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<int> CloseInterruptedCallsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public List<AttendanceIntervalRecord> Sessions { get; } = [];

        public Task<IReadOnlyList<CallHistoryRecord>> GetCallsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CallHistoryRecord>>(Sessions.Select(s =>
                new CallHistoryRecord(s.CallId, s.FirstSeenAtUtc, s.OfflineAtUtc, 1, s.Duration, s.Status)).ToList());

        public Task<IReadOnlyList<AttendanceIntervalRecord>> GetCallIntervalsAsync(Guid callId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<AttendanceIntervalRecord>>(Sessions.Where(s => s.CallId == callId).ToList());

        public Task DeleteCallAsync(Guid callId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task DeleteIntervalAsync(Guid intervalId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<int> DeleteAllHistoryAsync(Guid? exceptCallId, CancellationToken cancellationToken = default) =>
            Task.FromResult(0);

        public Task<HistoryArchive> ExportHistoryAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryArchive());

        public Task<HistoryImportResult> ImportHistoryAsync(HistoryArchive archive, CancellationToken cancellationToken = default) =>
            Task.FromResult(new HistoryImportResult(0, 0));

        public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    internal sealed class FakeClock : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
        public long GetMonotonicTimestamp() => UtcNow.UtcTicks;
        public TimeSpan GetElapsedTime(long startTimestamp, long endTimestamp) =>
            TimeSpan.FromTicks(endTimestamp - startTimestamp);
    }

    internal sealed class FakeLogger : IDiagnosticLogger
    {
        public Task WriteAsync(
            DiagnosticLogLevel level,
            string eventName,
            string message,
            Exception? exception = null,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeConfirmationDialog : IConfirmationDialogService
    {
        public Task<bool> ConfirmAsync(string title, string message, string confirmText) =>
            Task.FromResult(false);
    }
}

internal static class CommandTestExtensions
{
    public static async Task ExecuteAsyncIfPossible(this System.Windows.Input.ICommand command)
    {
        Assert.True(command.CanExecute(null));
        command.Execute(null);
        await Task.Delay(300);
    }
}

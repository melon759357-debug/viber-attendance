using Microsoft.Data.Sqlite;
using ViberAttendance.Core.Attendance;
using ViberAttendance.Core.Configuration;
using ViberAttendance.Core.Models;
using ViberAttendance.Infrastructure;
using ViberAttendance.Persistence;

namespace ViberAttendance.Tests;

public sealed class PersistenceTests
{
    [Fact]
    public async Task InitializeCreatesRequiredTablesAndWalDatabase()
    {
        var fixture = CreateFixture();
        try
        {
            var initializer = new SqliteDatabaseInitializer(fixture.Settings, fixture.Logger);
            await initializer.InitializeAsync(cancellationToken: TestContext.Current.CancellationToken);

            await using var connection = new SqliteConnection($"Data Source={fixture.Settings.DatabasePath}");
            await connection.OpenAsync(cancellationToken: TestContext.Current.CancellationToken);
            await using var tableCommand = connection.CreateCommand();
            tableCommand.CommandText = "SELECT name FROM sqlite_master WHERE type='table' ORDER BY name;";
            var names = new List<string>();
            await using (var reader = await tableCommand.ExecuteReaderAsync(cancellationToken: TestContext.Current.CancellationToken))
            {
                while (await reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken))
                {
                    names.Add(reader.GetString(0));
                }
            }

            Assert.Contains("calls", names);
            Assert.Contains("members", names);
            Assert.Contains("attendance_intervals", names);
            Assert.Contains("detection_events", names);
            Assert.Contains("app_sessions", names);

            await using var journalCommand = connection.CreateCommand();
            journalCommand.CommandText = "PRAGMA journal_mode;";
            Assert.Equal("wal", (string?)await journalCommand.ExecuteScalarAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    [Fact]
    public async Task AppSessionNormalStopWritesEndedAtAndShutdownType()
    {
        var fixture = CreateFixture();
        try
        {
            await new SqliteDatabaseInitializer(fixture.Settings, fixture.Logger).InitializeAsync(cancellationToken: TestContext.Current.CancellationToken);
            await using var service = new AppSessionService(fixture.Settings, fixture.Clock, fixture.Logger);
            await service.StartAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Empty(service.InterruptedSessionIds);

            await service.StopAsync("Normal", cancellationToken: TestContext.Current.CancellationToken);

            await using var connection = new SqliteConnection($"Data Source={fixture.Settings.DatabasePath}");
            await connection.OpenAsync(cancellationToken: TestContext.Current.CancellationToken);
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT shutdown_type, ended_at_utc FROM app_sessions LIMIT 1;";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.True(await reader.ReadAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal("Normal", reader.GetString(0));
            Assert.False(reader.IsDBNull(1));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    [Fact]
    public async Task StopMonitoringSnapshotsAreSavedAsClosedIntervals()
    {
        var fixture = CreateFixture();
        try
        {
            await new SqliteDatabaseInitializer(fixture.Settings, fixture.Logger).InitializeAsync(cancellationToken: TestContext.Current.CancellationToken);
            var repository = new AttendanceRepository(fixture.Settings);
            var started = DateTimeOffset.Parse("2026-07-17T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
            var callId = await repository.StartCallAsync(started, "测试通话", "0x1234", cancellationToken: TestContext.Current.CancellationToken);
            var observation = new ParticipantObservation(
                "测试成员",
                "uia-1",
                null,
                DetectionSource.UiAutomation,
                0.9,
                started);
            var member = await repository.ResolveMemberAsync(observation, cancellationToken: TestContext.Current.CancellationToken);
            var tracker = new ParticipantPresenceTracker(
                callId,
                2,
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(5));
            var resolved = new ResolvedParticipantObservation(
                member.MemberId,
                member.DisplayName,
                DetectionSource.UiAutomation,
                0.9,
                started,
                "uia-1");
            tracker.Apply([resolved], started);
            var online = tracker.Apply([resolved with { ObservedAtUtc = started.AddSeconds(2) }], started.AddSeconds(2));
            foreach (var snapshot in online.ChangedParticipants)
            {
                await repository.SaveIntervalAsync(snapshot, cancellationToken: TestContext.Current.CancellationToken);
            }

            var stopped = tracker.Stop(started.AddSeconds(12));
            foreach (var snapshot in stopped.ChangedParticipants)
            {
                await repository.SaveIntervalAsync(snapshot, cancellationToken: TestContext.Current.CancellationToken);
            }

            await repository.EndCallAsync(callId, started.AddSeconds(12), "ManualStop", cancellationToken: TestContext.Current.CancellationToken);
            await repository.FlushAsync(cancellationToken: TestContext.Current.CancellationToken);

            var intervals = await repository.GetCallIntervalsAsync(callId, cancellationToken: TestContext.Current.CancellationToken);
            var saved = Assert.Single(intervals);
            Assert.Equal("uia-1", saved.StableUiIdentity);
            Assert.Equal("uia-1", Assert.Single(online.Participants).StableUiIdentity);
            Assert.NotNull(saved.OfflineAtUtc);
            Assert.Equal(TimeSpan.FromSeconds(10), saved.Duration);
            var history = Assert.Single(await repository.GetCallsAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.NotNull(history.EndedAtUtc);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    [Fact]
    public async Task InterruptedCallIsClosedAtLastSeenTime()
    {
        var fixture = CreateFixture();
        try
        {
            await new SqliteDatabaseInitializer(fixture.Settings, fixture.Logger).InitializeAsync(cancellationToken: TestContext.Current.CancellationToken);
            var repository = new AttendanceRepository(fixture.Settings);
            var started = DateTimeOffset.Parse("2026-11-17T18:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
            var callId = await repository.StartCallAsync(started, "测试通话", "0x1234", cancellationToken: TestContext.Current.CancellationToken);
            var member = await repository.ResolveMemberAsync(new ParticipantObservation(
                "测试成员",
                "abc=",
                null,
                DetectionSource.UiAutomation,
                0.95,
                started), cancellationToken: TestContext.Current.CancellationToken);
            var intervalId = Guid.NewGuid();
            await repository.SaveIntervalAsync(new ParticipantPresenceSnapshot(
                intervalId,
                callId,
                member.MemberId,
                member.DisplayName,
                started,
                started.AddSeconds(2),
                started.AddMinutes(10),
                null,
                MemberPresenceState.Online,
                TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(2),
                TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(2),
                DetectionSource.UiAutomation,
                0.95), cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(1, await repository.CloseInterruptedCallsAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(0, await repository.CloseInterruptedCallsAsync(cancellationToken: TestContext.Current.CancellationToken));

            var saved = Assert.Single(await repository.GetCallIntervalsAsync(callId, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(started.AddMinutes(10), saved.OfflineAtUtc);
            Assert.Equal(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(2), saved.Duration);
            Assert.Equal(UserFacingStatuses.InterruptedStatus, saved.Status);

            var call = Assert.Single(await repository.GetCallsAsync(cancellationToken: TestContext.Current.CancellationToken));
            Assert.Equal(started.AddMinutes(10), call.EndedAtUtc);
            Assert.Equal(UserFacingStatuses.InterruptedStatus, call.Status);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    [Fact]
    public async Task HistoryExportImportsAgainAndCanDeleteOneIntervalOrAllCalls()
    {
        var fixture = CreateFixture();
        try
        {
            await new SqliteDatabaseInitializer(fixture.Settings, fixture.Logger).InitializeAsync(cancellationToken: TestContext.Current.CancellationToken);
            var repository = new AttendanceRepository(fixture.Settings);
            var started = new DateTimeOffset(2026, 11, 17, 18, 0, 0, TimeSpan.Zero);
            var callId = await repository.StartCallAsync(started, "测试通话", "window", cancellationToken: TestContext.Current.CancellationToken);
            var member = await repository.ResolveMemberAsync(new ParticipantObservation(
                "测试成员",
                "abc=",
                null,
                DetectionSource.UiAutomation,
                0.95,
                started), cancellationToken: TestContext.Current.CancellationToken);
            var intervalId = Guid.NewGuid();
            await repository.SaveIntervalAsync(new ParticipantPresenceSnapshot(
                intervalId,
                callId,
                member.MemberId,
                member.DisplayName,
                started,
                started,
                started.AddMinutes(5),
                started.AddMinutes(5),
                MemberPresenceState.Offline,
                TimeSpan.FromMinutes(5),
                TimeSpan.FromMinutes(5),
                DetectionSource.UiAutomation,
                0.95), cancellationToken: TestContext.Current.CancellationToken);
            await repository.EndCallAsync(callId, started.AddMinutes(5), "ManualStop", cancellationToken: TestContext.Current.CancellationToken);

            var archive = await repository.ExportHistoryAsync(cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal("viber-attendance-history", archive.Format);
            var exported = Assert.Single(archive.Calls);
            Assert.Equal("测试成员", Assert.Single(exported.Intervals).DisplayName);

            var again = await repository.ImportHistoryAsync(archive, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(0, again.ImportedCalls);
            Assert.Equal(1, again.SkippedCalls);

            await repository.DeleteCallAsync(callId, cancellationToken: TestContext.Current.CancellationToken);
            var imported = await repository.ImportHistoryAsync(archive, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(1, imported.ImportedCalls);
            Assert.Equal("测试成员", Assert.Single(await repository.GetCallIntervalsAsync(callId, cancellationToken: TestContext.Current.CancellationToken)).DisplayName);

            await repository.DeleteIntervalAsync(intervalId, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Empty(await repository.GetCallIntervalsAsync(callId, cancellationToken: TestContext.Current.CancellationToken));

            Assert.Equal(1, await repository.DeleteAllHistoryAsync(null, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Empty(await repository.GetCallsAsync(cancellationToken: TestContext.Current.CancellationToken));
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(fixture.Root, recursive: true);
        }
    }

    [Fact]
    public async Task MemberKeepsTheLatestNameAndIdentityForSheets()
    {
        var fixture = CreateFixture();
        try
        {
            await new SqliteDatabaseInitializer(fixture.Settings, fixture.Logger).InitializeAsync(cancellationToken: TestContext.Current.CancellationToken);
            var repository = new AttendanceRepository(fixture.Settings);
            var started = new DateTimeOffset(2026, 12, 5, 18, 0, 0, TimeSpan.Zero);
            var callId = await repository.StartCallAsync(started, "测试通话", "window", cancellationToken: TestContext.Current.CancellationToken);
            var first = await repository.ResolveMemberAsync(Observation("旧名字", "abc=", started), cancellationToken: TestContext.Current.CancellationToken);
            var renamed = await repository.ResolveMemberAsync(Observation("新名字", "abc=", started.AddMinutes(1)), cancellationToken: TestContext.Current.CancellationToken);
            var unnamed = await repository.ResolveMemberAsync(Observation("没编号", null, started), cancellationToken: TestContext.Current.CancellationToken);
            var tagged = await repository.ResolveMemberAsync(Observation("没编号", "xyz=", started.AddMinutes(1)), cancellationToken: TestContext.Current.CancellationToken);
            var sameNameOther = await repository.ResolveMemberAsync(Observation("新名字", "other=", started.AddMinutes(2)), cancellationToken: TestContext.Current.CancellationToken);

            Assert.Equal(first.MemberId, renamed.MemberId);
            Assert.Equal(unnamed.MemberId, tagged.MemberId);
            Assert.NotEqual(first.MemberId, sameNameOther.MemberId);

            await repository.SaveIntervalAsync(Snapshot(callId, renamed, started), cancellationToken: TestContext.Current.CancellationToken);
            await repository.SaveIntervalAsync(Snapshot(callId, tagged, started), cancellationToken: TestContext.Current.CancellationToken);
            var saved = await repository.GetCallIntervalsAsync(callId, cancellationToken: TestContext.Current.CancellationToken);
            Assert.Contains(saved, item => item.DisplayName == "新名字" && item.StableUiIdentity == "abc=");
            Assert.Contains(saved, item => item.DisplayName == "没编号" && item.StableUiIdentity == "xyz=");
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(fixture.Root, recursive: true);
        }

        static ParticipantObservation Observation(string name, string? identity, DateTimeOffset at) =>
            new(name, identity, null, DetectionSource.UiAutomation, 0.95, at);

        static ParticipantPresenceSnapshot Snapshot(Guid callId, ParticipantIdentity member, DateTimeOffset started) =>
            new(
                Guid.NewGuid(),
                callId,
                member.MemberId,
                member.DisplayName,
                started,
                started,
                started.AddMinutes(5),
                started.AddMinutes(5),
                MemberPresenceState.Offline,
                TimeSpan.FromMinutes(5),
                TimeSpan.FromMinutes(5),
                DetectionSource.UiAutomation,
                0.95);
    }

    private static Fixture CreateFixture()
    {
        var root = Path.Combine(Path.GetTempPath(), "ViberAttendance.Tests", Guid.NewGuid().ToString("N"));
        var paths = ApplicationPaths.ForRoot(root);
        paths.EnsureDirectories();
        var settings = new AppSettings();
        settings.Normalize(paths.DefaultDatabaseFile, paths.DefaultExportFolder);
        var clock = new SystemClock();
        var logger = new NullDiagnosticLogger();
        return new Fixture(root, settings, clock, logger);
    }

    private sealed record Fixture(
        string Root,
        AppSettings Settings,
        SystemClock Clock,
        NullDiagnosticLogger Logger);
}

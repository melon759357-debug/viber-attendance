using ViberAttendance.Core.Models;

namespace ViberAttendance.Core.Attendance;

public sealed class ParticipantPresenceTracker(
    Guid callId,
    int onlineConfirmationCount,
    TimeSpan offlineConfirmationTime,
    TimeSpan heartbeatInterval)
{
    private readonly Dictionary<Guid, Entry> _activeEntries = [];
    private readonly Dictionary<Guid, TimeSpan> _completedTotals = [];
    private readonly List<Entry> _entries = [];

    public PresenceTrackingUpdate Apply(
        IReadOnlyList<ResolvedParticipantObservation> observations,
        DateTimeOffset now)
    {
        var changed = new List<Entry>();
        var heartbeats = new List<Entry>();
        var observedByMember = observations
            .GroupBy(observation => observation.MemberId)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => item.Confidence).First());

        foreach (var observation in observedByMember.Values)
        {
            if (!_activeEntries.TryGetValue(observation.MemberId, out var entry))
            {
                entry = CreateEntry(observation, now);
                _activeEntries[observation.MemberId] = entry;
                _entries.Add(entry);
                changed.Add(entry);
                continue;
            }

            entry.DisplayName = observation.DisplayName;
            if (!string.IsNullOrWhiteSpace(observation.StableUiIdentity))
            {
                entry.StableUiIdentity = observation.StableUiIdentity;
            }

            entry.LastSeenAtUtc = now;
            entry.MissingSinceUtc = null;
            entry.Held = false;
            entry.Source = observation.Source;
            entry.Confidence = observation.Confidence;

            switch (entry.State)
            {
                case MemberPresenceState.CandidateOnline:
                    entry.ConsecutiveSeenCount++;
                    if (entry.ConsecutiveSeenCount >= onlineConfirmationCount)
                    {
                        entry.State = MemberPresenceState.Online;
                        entry.OnlineAtUtc = now;
                        entry.LastPersistedAtUtc = now;
                        changed.Add(entry);
                    }
                    break;

                case MemberPresenceState.CandidateOffline:
                    entry.State = MemberPresenceState.Online;
                    entry.LastPersistedAtUtc = now;
                    changed.Add(entry);
                    break;

                case MemberPresenceState.Online:
                    if (now - entry.LastPersistedAtUtc >= heartbeatInterval)
                    {
                        entry.LastPersistedAtUtc = now;
                        heartbeats.Add(entry);
                    }
                    break;
            }
        }

        foreach (var pair in _activeEntries.ToArray())
        {
            if (observedByMember.ContainsKey(pair.Key))
            {
                continue;
            }

            var entry = pair.Value;
            if (entry.State == MemberPresenceState.CandidateOnline)
            {
                _activeEntries.Remove(pair.Key);
                _entries.Remove(entry);
                continue;
            }

            if (entry.State == MemberPresenceState.Online)
            {
                entry.State = MemberPresenceState.CandidateOffline;
                changed.Add(entry);
            }

            if (entry.Held || entry.MissingSinceUtc is null)
            {
                entry.MissingSinceUtc = entry.Held ? now : entry.LastSeenAtUtc;
            }

            entry.Held = false;
            if (now - entry.MissingSinceUtc.Value < offlineConfirmationTime)
            {
                continue;
            }

            var offlineAt = entry.LastSeenAtUtc + offlineConfirmationTime;
            if (offlineAt > now)
            {
                offlineAt = now;
            }

            CompleteEntry(entry, offlineAt);
            _activeEntries.Remove(pair.Key);
            changed.Add(entry);
        }

        return CreateUpdate(now, changed, heartbeats);
    }

    /// <summary>
    /// 名单暂时读不到（例如 Viber 最小化）。不刷新最后看到的时间，也不判下线。
    /// 下一次真正读到名单时：还在的人接着原来那一段；不在的人从那时起再等离线时间，
    /// 下线时间按最后一次真正看到的时间算。
    /// </summary>
    public PresenceTrackingUpdate Hold(DateTimeOffset now)
    {
        foreach (var entry in _activeEntries.Values)
        {
            if (entry.State is MemberPresenceState.Online or MemberPresenceState.CandidateOffline)
            {
                entry.Held = true;
            }
        }

        return CreateUpdate(now, [], []);
    }

    public PresenceTrackingUpdate Stop(DateTimeOffset now) =>
        CloseOpenEntries(now, _ => now);

    public PresenceTrackingUpdate StopAtLastConfirmation(DateTimeOffset now) =>
        CloseOpenEntries(now, entry =>
        {
            var offlineAt = entry.LastSeenAtUtc + offlineConfirmationTime;
            return offlineAt > now ? now : offlineAt;
        });

    private PresenceTrackingUpdate CloseOpenEntries(DateTimeOffset now, Func<Entry, DateTimeOffset> offlineAt)
    {
        var changed = new List<Entry>();
        foreach (var entry in _activeEntries.Values)
        {
            if (entry.OnlineAtUtc is not null)
            {
                CompleteEntry(entry, offlineAt(entry));
                changed.Add(entry);
            }
        }

        _activeEntries.Clear();
        _entries.RemoveAll(entry => entry.OnlineAtUtc is null);
        return CreateUpdate(now, changed, []);
    }

    private Entry CreateEntry(ResolvedParticipantObservation observation, DateTimeOffset now)
    {
        var entry = new Entry
        {
            IntervalId = Guid.NewGuid(),
            MemberId = observation.MemberId,
            DisplayName = observation.DisplayName,
            StableUiIdentity = observation.StableUiIdentity,
            FirstSeenAtUtc = now,
            LastSeenAtUtc = now,
            LastPersistedAtUtc = now,
            State = onlineConfirmationCount <= 1
                ? MemberPresenceState.Online
                : MemberPresenceState.CandidateOnline,
            ConsecutiveSeenCount = 1,
            Source = observation.Source,
            Confidence = observation.Confidence,
            OnlineAtUtc = onlineConfirmationCount <= 1 ? now : null,
            PreviousTotal = _completedTotals.GetValueOrDefault(observation.MemberId)
        };
        return entry;
    }

    private void CompleteEntry(Entry entry, DateTimeOffset now)
    {
        entry.State = MemberPresenceState.Offline;
        entry.OfflineAtUtc = now;
        var duration = entry.OnlineAtUtc is DateTimeOffset onlineAt
            ? now - onlineAt
            : TimeSpan.Zero;
        _completedTotals[entry.MemberId] = entry.PreviousTotal + duration;
    }

    private PresenceTrackingUpdate CreateUpdate(
        DateTimeOffset now,
        IReadOnlyList<Entry> changed,
        IReadOnlyList<Entry> heartbeats) =>
        new(
            _entries.Select(entry => ToSnapshot(entry, now)).ToArray(),
            changed
                .DistinctBy(entry => entry.IntervalId)
                .Select(entry => ToSnapshot(entry, now))
                .ToArray(),
            heartbeats
                .DistinctBy(entry => entry.IntervalId)
                .Select(entry => ToSnapshot(entry, now))
                .ToArray());

    private ParticipantPresenceSnapshot ToSnapshot(Entry entry, DateTimeOffset now)
    {
        var currentDuration = entry.OnlineAtUtc is not DateTimeOffset onlineAt
            ? TimeSpan.Zero
            : (entry.OfflineAtUtc ?? now) - onlineAt;
        return new ParticipantPresenceSnapshot(
            entry.IntervalId,
            callId,
            entry.MemberId,
            entry.DisplayName,
            entry.FirstSeenAtUtc,
            entry.OnlineAtUtc,
            entry.LastSeenAtUtc,
            entry.OfflineAtUtc,
            entry.State,
            currentDuration,
            entry.PreviousTotal + currentDuration,
            entry.Source,
            entry.Confidence,
            entry.StableUiIdentity,
            entry.Held);
    }

    private sealed class Entry
    {
        internal Guid IntervalId { get; init; }
        internal Guid MemberId { get; init; }
        internal required string DisplayName { get; set; }
        internal string? StableUiIdentity { get; set; }
        internal DateTimeOffset FirstSeenAtUtc { get; init; }
        internal DateTimeOffset? OnlineAtUtc { get; set; }
        internal DateTimeOffset LastSeenAtUtc { get; set; }
        internal DateTimeOffset? OfflineAtUtc { get; set; }
        internal DateTimeOffset? MissingSinceUtc { get; set; }
        internal bool Held { get; set; }
        internal DateTimeOffset LastPersistedAtUtc { get; set; }
        internal MemberPresenceState State { get; set; }
        internal int ConsecutiveSeenCount { get; set; }
        internal DetectionSource Source { get; set; }
        internal double Confidence { get; set; }
        internal TimeSpan PreviousTotal { get; init; }
    }
}

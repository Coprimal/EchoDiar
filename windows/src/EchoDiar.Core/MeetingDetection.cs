using EchoDiar.Core;
using EchoDiar.Core.Audio;
using EchoDiar.Platform.Audio;

// The meeting detector's decisions, shared by the Windows and Linux detectors (EchoDiar.Platform's MeetingDetector):
// no audio API, no timers, so the tests run on every OS. DetectedMeeting keeps its EchoDiar.Platform.Audio namespace,
// so the App code that uses it is unchanged.
namespace EchoDiar.Platform.Audio
{
    /// <summary>A known meeting app whose mic capture has been active for at least 3 s (port of Swift <c>DetectedMeeting</c>).</summary>
    /// <param name="App">The matched table entry: its name, <see cref="MeetingApp.AppExe"/> (the perAppBehavior key) and
    /// <see cref="MeetingApp.IsBrowser"/>. Use it rather than <see cref="MeetingApps.ForExe"/>: the DEBUG
    /// <c>--meeting-app</c> stand-in is only in the detector's table.</param>
    /// <param name="Group">The app's processes when it was detected: <c>CaptureTarget.ForApp(Group)</c> records them.</param>
    /// <param name="Pid">The process whose capture session is active (a browser's audio utility process, a WebView2
    /// child, or the app itself).</param>
    public sealed record DetectedMeeting(MeetingApp App, AudioProcessGroup Group, int Pid)
    {
        public string Name => App.Name;

        /// <summary>The matched exe (one of <c>App.Exes</c>): the group's root exe.</summary>
        public string Exe => Group.Exe;

        /// <summary>The group's root process, the target of process loopback.</summary>
        public int RootPid => Group.RootPid;
    }
}

namespace EchoDiar.Core
{
    /// <summary>
    /// The detector's decisions, without COM or timers (port of Swift <c>MeetingDetector.evaluate</c> and
    /// <c>armConfirmation</c>): fed a fresh read with its time, it returns the events. Not thread-safe (the watch's lock).
    /// </summary>
    public sealed class MeetingDetection
    {
        public static readonly TimeSpan ConfirmDelay = TimeSpan.FromSeconds(3);

        private readonly Dictionary<string, TimeSpan> _confirming = []; // group exe → when a fresh read confirms it
        private readonly Dictionary<string, DetectedMeeting> _detected = [];

        /// <summary>A known app's group in a read: <see cref="Pid"/> is its first process with an active capture session, 0 if none.</summary>
        public sealed record Candidate(MeetingApp App, AudioProcessGroup Group, int Pid)
        {
            public bool Active => Pid != 0;
        }

        /// <summary>A Detected (true) or Ended (false) event.</summary>
        public readonly record struct Event(bool Detected, DetectedMeeting Meeting);

        /// <summary>The earliest pending confirmation: the owner reads again then. Null when none is pending.</summary>
        public TimeSpan? NextDue => _confirming.Count == 0 ? null : _confirming.Values.Min();

        /// <summary>
        /// The known apps' groups among <paramref name="rows"/> (each row's <c>HasRenderSession</c> here means it has a
        /// capture session, which is what <see cref="AudioProcessGrouping.Group"/> keeps groups by), by group exe. Of
        /// several groups with one exe (separate root processes), an active one wins. <paramref name="os"/> picks the
        /// grouping's names (default: the host's).
        /// </summary>
        public static IReadOnlyList<Candidate> Candidates(
            IReadOnlyList<MeetingApp> apps, IReadOnlyList<ProcessRow> rows, IReadOnlySet<int> activePids, HostOs? os = null)
        {
            var candidates = new Dictionary<string, Candidate>();
            foreach (var group in AudioProcessGrouping.Group(rows, os))
            {
                if (apps.FirstOrDefault(a => a.Exes.Contains(group.Exe, StringComparer.OrdinalIgnoreCase)) is not { } app) continue;
                var candidate = new Candidate(app, group, group.Pids.FirstOrDefault(activePids.Contains));
                if (!candidates.TryGetValue(group.Exe, out var known) || (!known.Active && candidate.Active)) candidates[group.Exe] = candidate;
            }
            return candidates.Values.ToList();
        }

        /// <summary>
        /// A fresh read at <paramref name="now"/>: an app that turns active waits <see cref="ConfirmDelay"/>, then a read
        /// that still finds it active detects it; a read that finds it inactive (or gone) cancels its confirmation, or ends
        /// its meeting.
        /// </summary>
        public List<Event> Update(IReadOnlyList<Candidate> candidates, TimeSpan now)
        {
            var events = new List<Event>();
            var byExe = candidates.ToDictionary(c => c.Group.Exe);
            foreach (var key in byExe.Keys.Union(_confirming.Keys).Union(_detected.Keys).ToList())
            {
                if (byExe.TryGetValue(key, out var candidate) && candidate.Active)
                {
                    if (_detected.ContainsKey(key)) continue;
                    if (!_confirming.TryGetValue(key, out var due))
                    {
                        _confirming[key] = now + ConfirmDelay;
                    }
                    else if (now >= due)
                    {
                        _confirming.Remove(key);
                        var meeting = new DetectedMeeting(candidate.App, candidate.Group, candidate.Pid);
                        _detected[key] = meeting;
                        events.Add(new Event(true, meeting));
                    }
                }
                else
                {
                    _confirming.Remove(key);
                    if (_detected.Remove(key, out var meeting)) events.Add(new Event(false, meeting));
                }
            }
            return events;
        }

        /// <summary>Forgets every confirmation and detected app (Stop: no Ended).</summary>
        public void Reset()
        {
            _confirming.Clear();
            _detected.Clear();
        }
    }
}

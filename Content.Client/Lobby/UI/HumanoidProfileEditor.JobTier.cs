// #Cythisiax Added - Job tier rows in the lobby job list. NCRA jobs sit inside Officer, NCO and Enlisted
// rows, and the right side of each row says which of its jobs you've set a priority on, so you can tell
// at a glance without opening it. Opening a row shows a rank dropdown on top, roles that can't wear the
// picked rank go grey with the reason, but their priority can still be set since that's saved per job.
// In tiers where each job is a rank, like the Brotherhood castes or a Legion ladder, picking a rank
// moves your priority over to that job. Otherwise looks only, the priorities still go on each job like always.

using Content.Client._Misfits.JobTier;
using Content.Shared.Roles;
using Robust.Client.UserInterface.Controls;
using Content.Shared.Preferences;

namespace Content.Client.Lobby.UI
{
    public sealed partial class HumanoidProfileEditor
    {
        private readonly List<JobTierGroup> _jobTierGroups = new();

        private void SetupTierRanks(IEnumerable<JobTierGroup> groups)
        {
            foreach (var group in groups)
            {
                group.OnRankJobPicked = OnTierRankJobPicked;
                group.SetupRank(RankPreferences, Profile?.Name, out _, Profile?.JobPriorities);
            }
        }

        // in a tier where each job is a rank, picking a rank moves the ladder's priority onto that job
        private void OnTierRankJobPicked(IReadOnlyList<JobPrototype> ladder, JobPrototype picked)
        {
            if (Profile == null)
                return;

            var best = JobPriority.Never;
            foreach (var job in ladder)
            {
                if (Profile.JobPriorities.TryGetValue(job.ID, out var priority) && priority > best)
                    best = priority;
            }

            if (best == JobPriority.Never)
                return;

            var profile = Profile;
            foreach (var job in ladder)
                profile = profile.WithJobPriority(job.ID, job.ID == picked.ID ? best : JobPriority.Never);

            Profile = NormalizeSingleHighPriority(profile, best == JobPriority.High ? picked.ID : null);
            ReloadPreview();
            UpdateJobPriorities();
            SetDirty();
        }

        private void UpdateJobTierSummaries()
        {
            foreach (var group in _jobTierGroups)
            {
                var parts = new List<string>();
                foreach (var job in group.TierJobs)
                {
                    if (Profile == null || !Profile.JobPriorities.TryGetValue(job.ID, out var priority)
                        || priority == JobPriority.Never)
                        continue;

                    var priorityName = Loc.GetString($"humanoid-profile-editor-job-priority-{priority.ToString().ToLowerInvariant()}-button");
                    parts.Add(Loc.GetString("job-tier-job-priority", ("job", group.ShortName(job)), ("priority", priorityName)));
                }

                group.SetHeader(parts.Count == 0 ? null : string.Join("  ·  ", parts));
            }
        }
    }
}

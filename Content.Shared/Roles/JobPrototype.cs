using Content.Shared.Access;
using Content.Shared._Misfits.Overwatch;
using Content.Shared.Customization.Systems;
using Content.Shared.Dataset;
using Content.Shared.Players.PlayTimeTracking;
using Content.Shared.Roles;
using Content.Shared.StatusIcon;
using Robust.Shared.Prototypes;

namespace Content.Shared.Roles
{
    /// <summary>
    ///     Describes information for a single job on the station.
    /// </summary>
    [Prototype("job")]
    public sealed partial class JobPrototype : IPrototype
    {
        [ViewVariables]
        [IdDataField]
        public string ID { get; private set; } = default!;

        [DataField("playTimeTracker", required: true)]
        public ProtoId<PlayTimeTrackerPrototype> PlayTimeTracker { get; private set; } = string.Empty;

        [DataField("supervisors")]
        public string Supervisors { get; private set; } = "nobody";

        /// <summary>
        ///     The name of this job as displayed to players.
        /// </summary>
        [DataField("name")]
        public string Name { get; private set; } = string.Empty;

        [ViewVariables(VVAccess.ReadOnly)]
        public string LocalizedName => Loc.GetString(Name);

        /// <summary>
        ///     The name of this job as displayed to players.
        /// </summary>
        [DataField("description")]
        public string? Description { get; private set; }

        [ViewVariables(VVAccess.ReadOnly)]
        public string? LocalizedDescription => Description is null ? null : Loc.GetString(Description);

        [DataField("requirements")]
        public List<CharacterRequirement>? Requirements;

        [DataField("joinNotifyCrew")]
        public bool JoinNotifyCrew { get; private set; } = false;

        [DataField("requireAdminNotify")]
        public bool RequireAdminNotify { get; private set; } = false;

        [DataField("setPreference")]
        public bool SetPreference { get; private set; } = true;

        /// <summary>
        ///     Whether this job should show in the ID Card Console.
        ///     If set to null, it will default to SetPreference's value.
        /// </summary>
        [DataField]
        public bool? OverrideConsoleVisibility { get; private set; } = null;

        [DataField("canBeAntag")]
        public bool CanBeAntag { get; private set; } = true;

        /// <summary>
        /// Nyano/DV: For e.g. prisoners, they'll never use their latejoin spawner.
        /// </summary>
        [DataField("alwaysUseSpawner")]
        public bool AlwaysUseSpawner { get; set; } = false;

        /// <summary>
        ///     Whether this job is a head.
        ///     The job system will try to pick heads before other jobs on the same priority level.
        /// </summary>
        [DataField("weight")]
        public int Weight { get; private set; }

        /// <summary>
        /// How to sort this job relative to other jobs in the UI.
        /// Jobs with a higher value with sort before jobs with a lower value.
        /// If not set, <see cref="Weight"/> is used as a fallback.
        /// </summary>
        [DataField]
        public int? DisplayWeight { get; private set; }

        public int RealDisplayWeight => DisplayWeight ?? Weight;

        /// <summary>
        /// When true, a thin visual separator is drawn above this job row in the character UI,
        /// marking the start of a new rank group.
        /// </summary>
        [DataField]
        public bool ShowBorder { get; private set; } = false;

        /// <summary>
        ///     A numerical score for how much easier this job is for antagonists.
        ///     For traitors, reduces starting TC by this amount. Other gamemodes can use it for whatever they find fitting.
        /// </summary>
        [DataField("antagAdvantage")]
        public int AntagAdvantage = 0;

        [DataField("startingGear")]
        public ProtoId<StartingGearPrototype>? StartingGear { get; private set; }

        /// <summary>
        ///     If this has a value, it will randomly set the entity name of the
        ///     entity upon spawn based on the dataset.
        /// </summary>
        [DataField]
        public ProtoId<LocalizedDatasetPrototype>? NameDataset;

        /// <summary>
        ///   A list of requirements that when satisfied, add or replace from the base starting gear.
        /// </summary>
        [DataField("conditionalStartingGear")]
        public List<ConditionalStartingGear>? ConditionalStartingGears { get; private set; }

        /// <summary>
        /// Use this to spawn in as a non-humanoid (borg, test subject, etc.)
        /// Starting gear will be ignored.
        /// If you want to just add special attributes to a humanoid, use AddComponentSpecial instead.
        /// </summary>
        [DataField("jobEntity")]
        public EntProtoId? JobEntity = null;

        /// <summary>
        ///     When spawning a job entity, use the selected character species' body prototype instead
        ///     of the fixed <see cref="JobEntity"/> when a character profile is available.
        ///     This is intended for non-humanoid jobs with species-backed body variants.
        /// </summary>
        [DataField]
        public bool UseProfileSpeciesPrototype { get; private set; }

        [DataField]
        public ProtoId<JobIconPrototype> Icon { get; private set; } = "JobIconUnknown";

        [DataField("special", serverOnly: true)]
        public JobSpecial[] Special { get; private set; } = Array.Empty<JobSpecial>();

        [DataField("afterLoadoutSpecial", serverOnly: true)]
        public JobSpecial[] AfterLoadoutSpecial { get; private set; } = [];

        [DataField("access")]
        public IReadOnlyCollection<ProtoId<AccessLevelPrototype>> Access { get; private set; } = Array.Empty<ProtoId<AccessLevelPrototype>>();

        [DataField("accessGroups")]
        public IReadOnlyCollection<ProtoId<AccessGroupPrototype>> AccessGroups { get; private set; } = Array.Empty<ProtoId<AccessGroupPrototype>>();

        [DataField("extendedAccess")]
        public IReadOnlyCollection<ProtoId<AccessLevelPrototype>> ExtendedAccess { get; private set; } = Array.Empty<ProtoId<AccessLevelPrototype>>();

        [DataField("extendedAccessGroups")]
        public IReadOnlyCollection<ProtoId<AccessGroupPrototype>> ExtendedAccessGroups { get; private set; } = Array.Empty<ProtoId<AccessGroupPrototype>>();

        [DataField]
        public bool Whitelisted;

        /// <summary>
        ///     If true, this job is completely hidden from the lobby UI
        ///     unless the player is on the server whitelist.
        /// </summary>
        [DataField]
        public bool HideWithoutWhitelist; // #Misfits Change

        /// <summary>
        ///     If true, this job is completely hidden from the lobby UI
        ///     unless the player has an explicit job whitelist entry for it.
        /// </summary>
        [DataField]
        public bool HideWithoutJobWhitelist; // #Misfits Change

        /// <summary>
        ///     If true, this job is hidden from the lobby UI until its
        ///     playtime-based requirements are met or bypassed by job whitelist.
        /// </summary>
        [DataField]
        public bool HideIfPlaytimeRequirementsNotMet; // #Misfits Change

        /// <summary>
        ///     If true, an explicit job whitelist entry bypasses playtime-based
        ///     requirements for this job.
        /// </summary>
        [DataField]
        public bool JobWhitelistBypassesRoleTimers; // #Misfits Change

        [DataField]
        public bool SpawnLoadout = true;

        [DataField]
        public bool ApplyTraits = true;

        [DataField]
        public ProtoId<OverwatchCategoryPrototype>? OverwatchCategory { get; private set; }

        [DataField]
        public Content.Shared._Misfits.FactionRank.JobRank? Rank { get; private set; } // #Cythisiax Added - the rank this job wears, set right in the job yaml

        [DataField]
        public ProtoId<Content.Shared._Misfits.JobTier.JobTierPrototype>? Tier { get; private set; } // #Cythisiax Added - groups this job under a tier row in the job lists, looks only

        [DataField]
        public string? RankLine { get; private set; } // #Cythisiax Added - jobs in one tier row sharing this are one rank ladder with its own dropdown
    }

    /// <summary>
    ///   Starting gear that will only be applied upon satisfying requirements.
    /// </summary>
    [DataDefinition]
    public sealed partial class ConditionalStartingGear
    {
        /// <summary>
        ///   The requirements to check.
        /// </summary>
        [DataField(required: true)]
        public List<CharacterRequirement> Requirements;

        /// <summary>
        ///   The starting gear to apply, replacing the equivalent slots.
        /// </summary>
        [DataField(required: true)]
        public ProtoId<StartingGearPrototype> Id { get; private set; }
    }

    /// <summary>
    /// Sorts <see cref="JobPrototype"/>s appropriately for display in the UI,
    /// respecting their <see cref="JobPrototype.Weight"/>.
    /// </summary>
    public sealed class JobUIComparer : IComparer<JobPrototype>
    {
        public static readonly JobUIComparer Instance = new();

        public int Compare(JobPrototype? x, JobPrototype? y)
        {
            if (ReferenceEquals(x, y))
                return 0;
            if (ReferenceEquals(null, y))
                return 1;
            if (ReferenceEquals(null, x))
                return -1;

            var cmp = -x.RealDisplayWeight.CompareTo(y.RealDisplayWeight);
            if (cmp != 0)
                return cmp;
            return string.Compare(x.ID, y.ID, StringComparison.Ordinal);
        }
    }
}

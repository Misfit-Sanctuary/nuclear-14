using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Content.Server.Administration.Logs;
using Content.Server.Administration.Managers;
using Content.Shared.Administration.Logs;
using Content.Shared._Misfits.Administration;
using Content.Shared._Misfits.Special;
using Content.Shared.Clothing.Loadouts.Systems;
using Content.Shared.Database;
using Content.Shared.Humanoid;
using Content.Shared.Humanoid.Markings;
using Content.Shared.Preferences;
using Microsoft.EntityFrameworkCore;
using Robust.Shared.Enums;
using Robust.Shared.Network;
using Robust.Shared.Utility;
using Content.Shared.Roles;
using Robust.Shared.Prototypes;

namespace Content.Server.Database
{
    public abstract class ServerDbBase
    {
        private readonly ISawmill _opsLog;

        public event Action<DatabaseNotification>? OnNotificationReceived;

        /// <param name="opsLog">Sawmill to trace log database operations to.</param>
        public ServerDbBase(ISawmill opsLog)
        {
            _opsLog = opsLog;
        }

        #region Preferences
        public async Task<PlayerPreferences?> GetPlayerPreferencesAsync(
            NetUserId userId,
            CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);

            var prefs = await db.DbContext
                .Preference
                .Include(p => p.Profiles).ThenInclude(h => h.Jobs)
                .Include(p => p.Profiles).ThenInclude(h => h.Antags)
                .Include(p => p.Profiles).ThenInclude(h => h.Traits)
                .Include(p => p.Profiles).ThenInclude(h => h.Loadouts)
                .AsSingleQuery()
                .SingleOrDefaultAsync(p => p.UserId == userId.UserId, cancel);

            if (prefs is null || prefs.Profiles.Count == 0)
                return null;

            var maxSlot = prefs.Profiles.Max(p => p.Slot) + 1;
            var profiles = new Dictionary<int, ICharacterProfile>(maxSlot);
            foreach (var profile in prefs.Profiles)
            {
                profiles[profile.Slot] = ConvertProfiles(profile);
            }

            return new PlayerPreferences(profiles, prefs.SelectedCharacterSlot, Color.FromHex(prefs.AdminOOCColor), prefs.AnonymousRoundEndReport);
        }

        public async Task SaveSelectedCharacterIndexAsync(NetUserId userId, int index)
        {
            await using var db = await GetDb();

            await SetSelectedCharacterSlotAsync(userId, index, db.DbContext);

            await db.DbContext.SaveChangesAsync();
        }

        public async Task SaveCharacterSlotAsync(NetUserId userId, ICharacterProfile? profile, int slot)
        {
            await using var db = await GetDb();

            if (profile is null)
            {
                await DeleteCharacterSlot(db.DbContext, userId, slot);
                await db.DbContext.SaveChangesAsync();
                return;
            }

            if (profile is not HumanoidCharacterProfile humanoid)
            {
                // TODO: Handle other ICharacterProfile implementations properly
                throw new NotImplementedException();
            }

            var existingProfile = db.DbContext.Profile
                .Include(p => p.Preference)
                .Where(p => p.Preference.UserId == userId.UserId)
                .Include(p => p.Jobs)
                .Include(p => p.Antags)
                .Include(p => p.Traits)
                .Include(p => p.Loadouts)
                .AsSplitQuery()
                .SingleOrDefault(h => h.Slot == slot);

            if (existingProfile != null)
            {
                // Update the existing tracked entity in-place so EF Core diffs the changes correctly.
                ConvertProfiles(humanoid, slot, existingProfile);
            }
            else
            {
                // New slot — create and attach to the preference row.
                var newProfile = ConvertProfiles(humanoid, slot);
                var prefs = await db.DbContext
                    .Preference
                    .Include(p => p.Profiles)
                    .SingleAsync(p => p.UserId == userId.UserId);

                prefs.Profiles.Add(newProfile);
            }

            await db.DbContext.SaveChangesAsync();
        }

        private static async Task DeleteCharacterSlot(ServerDbContext db, NetUserId userId, int slot)
        {
            var profile = await db.Profile.Include(p => p.Preference)
                .Where(p => p.Preference.UserId == userId.UserId && p.Slot == slot)
                .SingleOrDefaultAsync();

            if (profile == null)
            {
                return;
            }

            db.Profile.Remove(profile);
        }

        public async Task<PlayerPreferences> InitPrefsAsync(NetUserId userId, ICharacterProfile defaultProfile)
        {
            await using var db = await GetDb();

            var profile = ConvertProfiles((HumanoidCharacterProfile) defaultProfile, 0);
            var prefs = new Preference
            {
                UserId = userId.UserId,
                SelectedCharacterSlot = 0,
                AdminOOCColor = Color.Red.ToHex()
            };

            prefs.Profiles.Add(profile);

            db.DbContext.Preference.Add(prefs);

            await db.DbContext.SaveChangesAsync();

            return new PlayerPreferences(new[] { new KeyValuePair<int, ICharacterProfile>(0, defaultProfile) }, 0, Color.FromHex(prefs.AdminOOCColor), prefs.AnonymousRoundEndReport);
        }

        public async Task DeleteSlotAndSetSelectedIndex(NetUserId userId, int deleteSlot, int newSlot)
        {
            await using var db = await GetDb();

            await DeleteCharacterSlot(db.DbContext, userId, deleteSlot);
            await SetSelectedCharacterSlotAsync(userId, newSlot, db.DbContext);

            await db.DbContext.SaveChangesAsync();
        }

        public async Task SaveAdminOOCColorAsync(NetUserId userId, Color color)
        {
            await using var db = await GetDb();
            var prefs = await db.DbContext
                .Preference
                .Include(p => p.Profiles)
                .SingleAsync(p => p.UserId == userId.UserId);
            prefs.AdminOOCColor = color.ToHex();

            await db.DbContext.SaveChangesAsync();

        }

        // #Cythisiax Added - persist the round-end report anonymity toggle.
        public async Task SaveRoundEndReportAnonymityAsync(NetUserId userId, bool anonymous)
        {
            await using var db = await GetDb();
            var prefs = await db.DbContext
                .Preference
                .Include(p => p.Profiles)
                .SingleAsync(p => p.UserId == userId.UserId);
            prefs.AnonymousRoundEndReport = anonymous;

            await db.DbContext.SaveChangesAsync();
        }

        private static async Task SetSelectedCharacterSlotAsync(NetUserId userId, int newSlot, ServerDbContext db)
        {
            var prefs = await db.Preference.SingleAsync(p => p.UserId == userId.UserId);
            prefs.SelectedCharacterSlot = newSlot;
        }

        private static HumanoidCharacterProfile ConvertProfiles(Profile profile)
        {
            var jobs = profile.Jobs.ToDictionary(j => j.JobName, j => (JobPriority) j.Priority);
            var antags = profile.Antags.Select(a => a.AntagName);
            var traits = profile.Traits.Select(t => t.TraitName);
            var loadouts = profile.Loadouts.Select(Shared.Clothing.Loadouts.Systems.Loadout (l) => l);

            var sex = Sex.Male;
            if (Enum.TryParse<Sex>(profile.Sex, true, out var sexVal))
                sex = sexVal;

            var clothing = ClothingPreference.Jumpsuit;
            if (Enum.TryParse<ClothingPreference>(profile.Clothing, true, out var clothingVal))
                clothing = clothingVal;

            var backpack = BackpackPreference.Backpack;
            if (Enum.TryParse<BackpackPreference>(profile.Backpack, true, out var backpackVal))
                backpack = backpackVal;

            var spawnPriority = (SpawnPriorityPreference) profile.SpawnPriority;

            var gender = sex == Sex.Male ? Gender.Male : Gender.Female;
            if (Enum.TryParse<Gender>(profile.Gender, true, out var genderVal))
                gender = genderVal;

            // Corvax-TTS-Start
            var voice = profile.Voice;
            if (voice == String.Empty)
                voice = SharedHumanoidAppearanceSystem.DefaultSexVoice[sex];
            // Corvax-TTS-End

            // ReSharper disable once ConditionalAccessQualifierIsNonNullableAccordingToAPIContract
            var markingsRaw = profile.Markings?.Deserialize<List<string>>();

            List<Marking> markings = new();
            if (markingsRaw != null)
            {
                foreach (var marking in markingsRaw)
                {
                    var parsed = Marking.ParseFromDbString(marking);

                    if (parsed is null) continue;

                    markings.Add(parsed);
                }
            }

            // #Cythisiax Added - Restore roundstart prosthetics (CustomBaseLayers) persisted in the DB. Stored as a
            // list of "{layer}@{id}@{colorHex}" strings, mirroring how Markings are persisted. We deliberately do NOT
            // resolve the prototype manager here (DB work runs on thread-pool threads without IoC context); instead
            // the constructor's DEBUG-only prototype assert is caught so removed prototypes are skipped instead of
            // crashing pref loading. Unknown ids are also safely ignored at roundstart (see RoundstartProstheticSystem).
            var customBaseLayers = new Dictionary<HumanoidVisualLayers, CustomBaseLayerInfo>();
            var customBaseLayersRaw = profile.CustomBaseLayers?.Deserialize<List<string>>();
            if (customBaseLayersRaw != null)
            {
                foreach (var entry in customBaseLayersRaw)
                {
                    var parts = entry.Split('@');
                    if (parts.Length < 2
                        || !Enum.TryParse<HumanoidVisualLayers>(parts[0], true, out var layer)
                        || string.IsNullOrEmpty(parts[1]))
                        continue;

                    var id = parts[1];
                    var color = parts.Length >= 3 && !string.IsNullOrEmpty(parts[2])
                        && Color.TryFromHex(parts[2], out var parsedColor)
                        ? parsedColor
                        : (Color?) null;

                    try
                    {
                        customBaseLayers[layer] = new CustomBaseLayerInfo(id, color);
                    }
                    catch (DebugAssertException)
                    {
                        // Prosthetic prototype no longer exists in content; skip it.
                    }
                }
            }

            var barkVoice = profile.BarkVoice ?? SharedHumanoidAppearanceSystem.DefaultBarkVoice; // Corvax-Fallout-Barks
            var speechVerbPreference = string.IsNullOrEmpty(profile.SpeechVerbPreference) ? "Default" : profile.SpeechVerbPreference; // #Misfits Add - vocal style
            var special = SpecialProfile.EnsureValid(new SpecialProfile
            {
                Strength = profile.SpecialStrength,
                Perception = profile.SpecialPerception,
                Endurance = profile.SpecialEndurance,
                Charisma = profile.SpecialCharisma,
                Intelligence = profile.SpecialIntelligence,
                Agility = profile.SpecialAgility,
                Luck = profile.SpecialLuck,
            });

            var humanoid = new HumanoidCharacterProfile(
                profile.CharacterName,
                profile.FlavorText,
                profile.Species,
                voice, // Corvax-TTS
                profile.CustomSpecieName,
                profile.Height,
                profile.Width,
                profile.Age,
                sex,
                gender,
                profile.DisplayPronouns,
                profile.StationAiName,
                profile.CyborgName,
                new HumanoidCharacterAppearance(
                    profile.HairName,
                    Color.FromHex(profile.HairColor),
                    profile.FacialHairName,
                    Color.FromHex(profile.FacialHairColor),
                    Color.FromHex(profile.EyeColor),
                    Color.FromHex(profile.SkinColor),
                    markings,
                    customBaseLayers // #Cythisiax Added - restore roundstart prosthetics from DB
                ),
                spawnPriority,
                jobs,
                clothing,
                backpack,
                (PreferenceUnavailableMode) profile.PreferenceUnavailable,
                antags.ToHashSet(),
                traits.ToHashSet(),
                loadouts.Select(l => new LoadoutPreference(l.LoadoutName)
                {
                    CustomName = l.CustomName, CustomDescription = l.CustomDescription,
                    CustomColorTint = l.CustomColorTint, CustomHeirloom = l.CustomHeirloom, Selected = true,
                    Job = l.Job, // #Cythisiax Added - the role this pick belongs to
                }).ToHashSet(),
                barkVoice, // Corvax-Fallout-Barks
                speechVerbPreference // #Misfits Add - vocal style
            );

            return humanoid.WithSpecial(special);
        }

        private static Profile ConvertProfiles(HumanoidCharacterProfile humanoid, int slot, Profile? profile = null)
        {
            profile ??= new Profile();
            var appearance = (HumanoidCharacterAppearance) humanoid.CharacterAppearance;
            List<string> markingStrings = new();
            foreach (var marking in appearance.Markings)
            {
                markingStrings.Add(marking.ToString());
            }
            var markings = JsonSerializer.SerializeToDocument(markingStrings);

            // #Cythisiax Added - Persist roundstart prosthetics (CustomBaseLayers) as "{layer}@{id}@{colorHex}"
            // strings so they survive round/server restarts (mirrors how Markings are stored).
            List<string> customBaseLayerStrings = new();
            foreach (var (layer, info) in appearance.CustomBaseLayers)
            {
                if (info.Id is not { } id)
                    continue;
                customBaseLayerStrings.Add($"{layer}@{id}@{info.Color?.ToHex() ?? ""}");
            }
            profile.CustomBaseLayers = JsonSerializer.SerializeToDocument(customBaseLayerStrings);

            profile.CharacterName = humanoid.Name;
            profile.FlavorText = humanoid.FlavorText;
            profile.Species = humanoid.Species;
            profile.Voice = humanoid.Voice; // Corvax-TTS
            profile.CustomSpecieName = humanoid.Customspeciename;
            profile.Age = humanoid.Age;
            profile.Sex = humanoid.Sex.ToString();
            profile.Gender = humanoid.Gender.ToString();
            profile.DisplayPronouns = humanoid.DisplayPronouns;
            profile.StationAiName = humanoid.StationAiName;
            profile.CyborgName = humanoid.CyborgName;
            profile.Height = humanoid.Height;
            profile.Width = humanoid.Width;
            profile.HairName = appearance.HairStyleId;
            profile.HairColor = appearance.HairColor.ToHex();
            profile.FacialHairName = appearance.FacialHairStyleId;
            profile.FacialHairColor = appearance.FacialHairColor.ToHex();
            profile.EyeColor = appearance.EyeColor.ToHex();
            profile.SkinColor = appearance.SkinColor.ToHex();
            profile.Clothing = humanoid.Clothing.ToString();
            profile.Backpack = humanoid.Backpack.ToString();
            profile.SpawnPriority = (int) humanoid.SpawnPriority;
            profile.Markings = markings;
            profile.Slot = slot;
            profile.PreferenceUnavailable = (DbPreferenceUnavailableMode) humanoid.PreferenceUnavailable;
            var special = SpecialProfile.EnsureValid(humanoid.Special);
            profile.SpecialStrength = special.Strength;
            profile.SpecialPerception = special.Perception;
            profile.SpecialEndurance = special.Endurance;
            profile.SpecialCharisma = special.Charisma;
            profile.SpecialIntelligence = special.Intelligence;
            profile.SpecialAgility = special.Agility;
            profile.SpecialLuck = special.Luck;

            profile.Jobs.Clear();

            // Enforce single high-priority job constraint
            var jobsToAdd = new List<Job>();
            bool foundHighPriority = false;

            foreach (var (jobId, priority) in humanoid.JobPriorities
                .Where(j => j.Value != JobPriority.Never))
            {
                var actualPriority = priority;

                // Only allow one High-priority job; demote others to Medium
                if (priority == JobPriority.High)
                {
                    if (foundHighPriority)
                        actualPriority = JobPriority.Medium;
                    else
                        foundHighPriority = true;
                }

                jobsToAdd.Add(new Job { JobName = jobId, Priority = (DbJobPriority) actualPriority });
            }

            profile.Jobs.AddRange(jobsToAdd);

            profile.Antags.Clear();
            profile.Antags.AddRange(
                humanoid.AntagPreferences
                    .Select(a => new Antag { AntagName = a })
            );

            profile.Traits.Clear();
            profile.Traits.AddRange(
                humanoid.TraitPreferences
                        .Select(t => new Trait { TraitName = t })
            );

            profile.Loadouts.Clear();
            profile.Loadouts.AddRange(humanoid.LoadoutPreferences
                .Select(l => new Loadout(l.LoadoutName, l.CustomName, l.CustomDescription, l.CustomColorTint, l.CustomHeirloom, l.Job))); // #Cythisiax Edited - keep the role

            profile.BarkVoice = humanoid.BarkVoice; // Corvax-Fallout-Barks
            profile.SpeechVerbPreference = humanoid.SpeechVerbPreference; // #Misfits Add - vocal style

            return profile;
        }
        #endregion

        #region User Ids
        public async Task<NetUserId?> GetAssignedUserIdAsync(string name)
        {
            await using var db = await GetDb();

            var assigned = await db.DbContext.AssignedUserId.SingleOrDefaultAsync(p => p.UserName == name);
            return assigned?.UserId is { } g ? new NetUserId(g) : default(NetUserId?);
        }

        public async Task AssignUserIdAsync(string name, NetUserId netUserId)
        {
            await using var db = await GetDb();

            db.DbContext.AssignedUserId.Add(new AssignedUserId
            {
                UserId = netUserId.UserId,
                UserName = name
            });

            await db.DbContext.SaveChangesAsync();
        }
        #endregion

        #region Bans
        /*
         * BAN STUFF
         */
        /// <summary>
        ///     Looks up a ban by id.
        ///     This will return a pardoned ban as well.
        /// </summary>
        /// <param name="id">The ban id to look for.</param>
        /// <returns>The ban with the given id or null if none exist.</returns>
        public abstract Task<ServerBanDef?> GetServerBanAsync(int id);

        /// <summary>
        ///     Looks up an user's most recent received un-pardoned ban.
        ///     This will NOT return a pardoned ban.
        ///     One of <see cref="address"/> or <see cref="userId"/> need to not be null.
        /// </summary>
        /// <param name="address">The ip address of the user.</param>
        /// <param name="userId">The id of the user.</param>
        /// <param name="hwId">The legacy HWId of the user.</param>
        /// <param name="modernHWIds">The modern HWIDs of the user.</param>
        /// <returns>The user's latest received un-pardoned ban, or null if none exist.</returns>
        public abstract Task<ServerBanDef?> GetServerBanAsync(
            IPAddress? address,
            NetUserId? userId,
            ImmutableArray<byte>? hwId,
            ImmutableArray<ImmutableArray<byte>>? modernHWIds);

        /// <summary>
        ///     Looks up an user's ban history.
        ///     This will return pardoned bans as well.
        ///     One of <see cref="address"/> or <see cref="userId"/> need to not be null.
        /// </summary>
        /// <param name="address">The ip address of the user.</param>
        /// <param name="userId">The id of the user.</param>
        /// <param name="hwId">The legacy HWId of the user.</param>
        /// <param name="modernHWIds">The modern HWIDs of the user.</param>
        /// <param name="includeUnbanned">Include pardoned and expired bans.</param>
        /// <returns>The user's ban history.</returns>
        public abstract Task<List<ServerBanDef>> GetServerBansAsync(
            IPAddress? address,
            NetUserId? userId,
            ImmutableArray<byte>? hwId,
            ImmutableArray<ImmutableArray<byte>>? modernHWIds,
            bool includeUnbanned);

        public abstract Task AddServerBanAsync(ServerBanDef serverBan);
        public abstract Task AddServerUnbanAsync(ServerUnbanDef serverUnban);

        // #Misfits Add - banlistall: all server bans without player filter
        public abstract Task<List<ServerBanDef>> GetAllServerBansAsync(bool includeUnbanned);

        public async Task EditServerBan(int id, string reason, NoteSeverity severity, DateTimeOffset? expiration, Guid editedBy, DateTimeOffset editedAt)
        {
            await using var db = await GetDb();

            var ban = await db.DbContext.Ban.SingleOrDefaultAsync(b => b.Id == id);
            if (ban is null)
                return;
            ban.Severity = severity;
            ban.Reason = reason;
            ban.ExpirationTime = expiration?.UtcDateTime;
            ban.LastEditedById = editedBy;
            ban.LastEditedAt = editedAt.UtcDateTime;
            await db.DbContext.SaveChangesAsync();
        }

        protected static async Task<ServerBanExemptFlags?> GetBanExemptionCore(
            DbGuard db,
            NetUserId? userId,
            CancellationToken cancel = default)
        {
            if (userId == null)
                return null;

            var exemption = await db.DbContext.BanExemption
                .SingleOrDefaultAsync(e => e.UserId == userId.Value.UserId, cancellationToken: cancel);

            return exemption?.Flags;
        }

        public async Task UpdateBanExemption(NetUserId userId, ServerBanExemptFlags flags)
        {
            await using var db = await GetDb();

            if (flags == 0)
            {
                // Delete whatever is there.
                await db.DbContext.BanExemption.Where(u => u.UserId == userId.UserId).ExecuteDeleteAsync();
                return;
            }

            var exemption = await db.DbContext.BanExemption.SingleOrDefaultAsync(u => u.UserId == userId.UserId);
            if (exemption == null)
            {
                exemption = new ServerBanExemption
                {
                    UserId = userId
                };

                db.DbContext.BanExemption.Add(exemption);
            }

            exemption.Flags = flags;
            await db.DbContext.SaveChangesAsync();
        }

        public async Task<ServerBanExemptFlags> GetBanExemption(NetUserId userId, CancellationToken cancel)
        {
            await using var db = await GetDb(cancel);

            var flags = await GetBanExemptionCore(db, userId, cancel);
            return flags ?? ServerBanExemptFlags.None;
        }

        #endregion

        #region Role Bans
        /*
         * ROLE BANS
         */
        /// <summary>
        ///     Looks up a role ban by id.
        ///     This will return a pardoned role ban as well.
        /// </summary>
        /// <param name="id">The role ban id to look for.</param>
        /// <returns>The role ban with the given id or null if none exist.</returns>
        public abstract Task<ServerRoleBanDef?> GetServerRoleBanAsync(int id);

        /// <summary>
        ///     Looks up an user's role ban history.
        ///     This will return pardoned role bans based on the <see cref="includeUnbanned"/> bool.
        ///     Requires one of <see cref="address"/>, <see cref="userId"/>, or <see cref="hwId"/> to not be null.
        /// </summary>
        /// <param name="address">The IP address of the user.</param>
        /// <param name="userId">The NetUserId of the user.</param>
        /// <param name="hwId">The Hardware Id of the user.</param>
        /// <param name="modernHWIds">The modern HWIDs of the user.</param>
        /// <param name="includeUnbanned">Whether expired and pardoned bans are included.</param>
        /// <returns>The user's role ban history.</returns>
        public abstract Task<List<ServerRoleBanDef>> GetServerRoleBansAsync(IPAddress? address,
            NetUserId? userId,
            ImmutableArray<byte>? hwId,
            ImmutableArray<ImmutableArray<byte>>? modernHWIds,
            bool includeUnbanned);

        // #Misfits Add - banlistall: all role bans without player filter
        public abstract Task<List<ServerRoleBanDef>> GetAllServerRoleBansAsync(bool includeUnbanned);

        public abstract Task<ServerRoleBanDef> AddServerRoleBanAsync(ServerRoleBanDef serverRoleBan);
        public abstract Task AddServerRoleUnbanAsync(ServerRoleUnbanDef serverRoleUnban);

        public async Task EditServerRoleBan(int id, string reason, NoteSeverity severity, DateTimeOffset? expiration, Guid editedBy, DateTimeOffset editedAt)
        {
            await using var db = await GetDb();

            var ban = await db.DbContext.RoleBan.SingleOrDefaultAsync(b => b.Id == id);
            if (ban is null)
                return;
            ban.Severity = severity;
            ban.Reason = reason;
            ban.ExpirationTime = expiration?.UtcDateTime;
            ban.LastEditedById = editedBy;
            ban.LastEditedAt = editedAt.UtcDateTime;
            await db.DbContext.SaveChangesAsync();
        }
        #endregion

        #region Playtime
        public async Task<List<PlayTime>> GetPlayTimes(Guid player, CancellationToken cancel)
        {
            await using var db = await GetDb(cancel);

            return await db.DbContext.PlayTime
                .Where(p => p.PlayerId == player)
                .ToListAsync(cancel);
        }

        public async Task UpdatePlayTimes(IReadOnlyCollection<PlayTimeUpdate> updates)
        {
            await using var db = await GetDb();

            // Ideally I would just be able to send a bunch of UPSERT commands, but EFCore is a pile of garbage.
            // So... In the interest of not making this take forever at high update counts...
            // Bulk-load play time objects for all players involved.
            // This allows us to semi-efficiently load all entities we need in a single DB query.
            // Then we can update & insert without further round-trips to the DB.

            var players = updates.Select(u => u.User.UserId).Distinct().ToArray();
            var dbTimes = (await db.DbContext.PlayTime
                    .Where(p => players.Contains(p.PlayerId))
                    .ToArrayAsync())
                .GroupBy(p => p.PlayerId)
                .ToDictionary(g => g.Key, g => g.ToDictionary(p => p.Tracker, p => p));

            foreach (var (user, tracker, time) in updates)
            {
                if (dbTimes.TryGetValue(user.UserId, out var userTimes)
                    && userTimes.TryGetValue(tracker, out var ent))
                {
                    // Already have a tracker in the database, update it.
                    ent.TimeSpent = time;
                    continue;
                }

                // No tracker, make a new one.
                var playTime = new PlayTime
                {
                    Tracker = tracker,
                    PlayerId = user.UserId,
                    TimeSpent = time
                };

                db.DbContext.PlayTime.Add(playTime);
            }

            await db.DbContext.SaveChangesAsync();
        }

        #endregion

        #region Player Records
        /*
         * PLAYER RECORDS
         */
        public async Task UpdatePlayerRecord(
            NetUserId userId,
            string userName,
            IPAddress address,
            ImmutableTypedHwid? hwId)
        {
            await using var db = await GetDb();

            var record = await db.DbContext.Player.SingleOrDefaultAsync(p => p.UserId == userId.UserId);
            if (record == null)
            {
                db.DbContext.Player.Add(record = new Player
                {
                    FirstSeenTime = DateTime.UtcNow,
                    UserId = userId.UserId,
                });
            }

            record.LastSeenTime = DateTime.UtcNow;
            record.LastSeenAddress = address;
            record.LastSeenUserName = userName;
            record.LastSeenHWId = hwId;

            await db.DbContext.SaveChangesAsync();
        }

        public async Task<PlayerRecord?> GetPlayerRecordByUserName(string userName, CancellationToken cancel)
        {
            await using var db = await GetDb();

            // Sort by descending last seen time.
            // So if, due to account renames, we have two people with the same username in the DB,
            // the most recent one is picked.
            var record = await db.DbContext.Player
                .OrderByDescending(p => p.LastSeenTime)
                .FirstOrDefaultAsync(p => p.LastSeenUserName == userName, cancel);

            return record == null ? null : MakePlayerRecord(record);
        }

        public async Task<PlayerRecord?> GetPlayerRecordByUserId(NetUserId userId, CancellationToken cancel)
        {
            await using var db = await GetDb();

            var record = await db.DbContext.Player
                .SingleOrDefaultAsync(p => p.UserId == userId.UserId, cancel);

            return record == null ? null : MakePlayerRecord(record);
        }

        public async Task<string?> GetPlayerDiscordIdAsync(NetUserId userId, CancellationToken cancel)
        {
            await using var db = await GetDb(cancel);

            return await db.DbContext.Player
                .Where(p => p.UserId == userId.UserId)
                .Select(p => p.DiscordId)
                .SingleOrDefaultAsync(cancel);
        }

        public async Task SetPlayerDiscordIdAsync(NetUserId userId, string discordId)
        {
            await using var db = await GetDb();

            var existingLinkedPlayer = await db.DbContext.Player
                .Where(p => p.DiscordId == discordId && p.UserId != userId.UserId)
                .SingleOrDefaultAsync();

            if (existingLinkedPlayer != null)
                throw new InvalidOperationException("Discord account is already linked to another player account.");

            var record = await db.DbContext.Player
                .SingleOrDefaultAsync(p => p.UserId == userId.UserId);

            if (record == null)
                throw new InvalidOperationException($"No player record exists for {userId}.");

            record.DiscordId = discordId;
            await db.DbContext.SaveChangesAsync();
        }

        protected async Task<bool> PlayerRecordExists(DbGuard db, NetUserId userId)
        {
            return await db.DbContext.Player.AnyAsync(p => p.UserId == userId);
        }

        [return: NotNullIfNotNull(nameof(player))]
        protected PlayerRecord? MakePlayerRecord(Player? player)
        {
            if (player == null)
                return null;

            return new PlayerRecord(
                new NetUserId(player.UserId),
                new DateTimeOffset(NormalizeDatabaseTime(player.FirstSeenTime)),
                player.LastSeenUserName,
                new DateTimeOffset(NormalizeDatabaseTime(player.LastSeenTime)),
                player.LastSeenAddress,
                player.LastSeenHWId);
        }

        #endregion

        // #Misfits Change - Search players by partial name for whitelist admin UI
        #region Player Search

        public async Task<List<PlayerRecord>> SearchPlayersByName(string partialName, int limit, CancellationToken cancel)
        {
            await using var db = await GetDb();

            var lowerName = partialName.ToLower();
            var records = await db.DbContext.Player
                .Where(p => p.LastSeenUserName.ToLower().Contains(lowerName))
                .OrderByDescending(p => p.LastSeenTime)
                .Take(limit)
                .ToListAsync(cancel);

            return records.Select(r => MakePlayerRecord(r)!).ToList();
        }

        #endregion

        #region Connection Logs
        /*
         * CONNECTION LOG
         */
        public abstract Task<int> AddConnectionLogAsync(NetUserId userId,
            string userName,
            IPAddress address,
            ImmutableTypedHwid? hwId,
            float trust,
            ConnectionDenyReason? denied,
            int serverId);

        public async Task AddServerBanHitsAsync(int connection, IEnumerable<ServerBanDef> bans)
        {
            await using var db = await GetDb();

            foreach (var ban in bans)
            {
                db.DbContext.ServerBanHit.Add(new ServerBanHit
                {
                    ConnectionId = connection, BanId = ban.Id!.Value
                });
            }

            await db.DbContext.SaveChangesAsync();
        }

        #endregion

        #region Admin Ranks
        /*
         * ADMIN RANKS
         */
        public async Task<Admin?> GetAdminDataForAsync(NetUserId userId, CancellationToken cancel)
        {
            await using var db = await GetDb(cancel);

            return await db.DbContext.Admin
                .Include(p => p.Flags)
                .Include(p => p.AdminRank)
                .ThenInclude(p => p!.Flags)
                .AsSplitQuery() // tests fail because of a random warning if you dont have this!
                .SingleOrDefaultAsync(p => p.UserId == userId.UserId, cancel);
        }

        public abstract Task<((Admin, string? lastUserName)[] admins, AdminRank[])>
            GetAllAdminAndRanksAsync(CancellationToken cancel);

        public async Task<AdminRank?> GetAdminRankDataForAsync(int id, CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);

            return await db.DbContext.AdminRank
                .Include(r => r.Flags)
                .SingleOrDefaultAsync(r => r.Id == id, cancel);
        }

        public async Task RemoveAdminAsync(NetUserId userId, CancellationToken cancel)
        {
            await using var db = await GetDb(cancel);

            var admin = await db.DbContext.Admin.SingleAsync(a => a.UserId == userId.UserId, cancel);
            db.DbContext.Admin.Remove(admin);

            await db.DbContext.SaveChangesAsync(cancel);
        }

        public async Task AddAdminAsync(Admin admin, CancellationToken cancel)
        {
            await using var db = await GetDb(cancel);

            db.DbContext.Admin.Add(admin);

            await db.DbContext.SaveChangesAsync(cancel);
        }

        public async Task UpdateAdminAsync(Admin admin, CancellationToken cancel)
        {
            await using var db = await GetDb(cancel);

            var existing = await db.DbContext.Admin.Include(a => a.Flags).SingleAsync(a => a.UserId == admin.UserId, cancel);
            existing.Flags = admin.Flags;
            existing.Title = admin.Title;
            existing.AdminRankId = admin.AdminRankId;

            await db.DbContext.SaveChangesAsync(cancel);
        }

        public async Task RemoveAdminRankAsync(int rankId, CancellationToken cancel)
        {
            await using var db = await GetDb(cancel);

            var admin = await db.DbContext.AdminRank.SingleAsync(a => a.Id == rankId, cancel);
            db.DbContext.AdminRank.Remove(admin);

            await db.DbContext.SaveChangesAsync(cancel);
        }

        public async Task AddAdminRankAsync(AdminRank rank, CancellationToken cancel)
        {
            await using var db = await GetDb(cancel);

            db.DbContext.AdminRank.Add(rank);

            await db.DbContext.SaveChangesAsync(cancel);
        }

        public async Task<int> AddNewRound(Server server, params Guid[] playerIds)
        {
            await using var db = await GetDb();

            var players = await db.DbContext.Player
                .Where(player => playerIds.Contains(player.UserId))
                .ToListAsync();

            var round = new Round
            {
                StartDate = DateTime.UtcNow,
                Players = players,
                ServerId = server.Id
            };

            db.DbContext.Round.Add(round);

            await db.DbContext.SaveChangesAsync();

            return round.Id;
        }

        public async Task<Round> GetRound(int id)
        {
            await using var db = await GetDb();

            var round = await db.DbContext.Round
                .Include(round => round.Players)
                .SingleAsync(round => round.Id == id);

            return round;
        }

        public async Task AddRoundPlayers(int id, Guid[] playerIds)
        {
            await using var db = await GetDb();

            // ReSharper disable once SuggestVarOrType_Elsewhere
            Dictionary<Guid, int> players = await db.DbContext.Player
                .Where(player => playerIds.Contains(player.UserId))
                .ToDictionaryAsync(player => player.UserId, player => player.Id);

            foreach (var player in playerIds)
            {
                await db.DbContext.Database.ExecuteSqlAsync($"""
INSERT INTO player_round (players_id, rounds_id) VALUES ({players[player]}, {id}) ON CONFLICT DO NOTHING
""");
            }

            await db.DbContext.SaveChangesAsync();
        }

        [return: NotNullIfNotNull(nameof(round))]
        protected RoundRecord? MakeRoundRecord(Round? round)
        {
            if (round == null)
                return null;

            return new RoundRecord(
                round.Id,
                NormalizeDatabaseTime(round.StartDate),
                MakeServerRecord(round.Server));
        }

        public async Task UpdateAdminRankAsync(AdminRank rank, CancellationToken cancel)
        {
            await using var db = await GetDb(cancel);

            var existing = await db.DbContext.AdminRank
                .Include(r => r.Flags)
                .SingleAsync(a => a.Id == rank.Id, cancel);

            existing.Flags = rank.Flags;
            existing.Name = rank.Name;

            await db.DbContext.SaveChangesAsync(cancel);
        }
        #endregion

        #region Admin Logs

        public async Task<(Server, bool existed)> AddOrGetServer(string serverName)
        {
            await using var db = await GetDb();
            var server = await db.DbContext.Server
                .Where(server => server.Name.Equals(serverName))
                .SingleOrDefaultAsync();

            if (server != default)
                return (server, true);

            server = new Server
            {
                Name = serverName
            };

            db.DbContext.Server.Add(server);

            await db.DbContext.SaveChangesAsync();

            return (server, false);
        }

        [return: NotNullIfNotNull(nameof(server))]
        protected ServerRecord? MakeServerRecord(Server? server)
        {
            if (server == null)
                return null;

            return new ServerRecord(server.Id, server.Name);
        }

        public async Task AddAdminLogs(List<AdminLog> logs)
        {
            DebugTools.Assert(logs.All(x => x.RoundId > 0), "Adding logs with invalid round ids.");
            await using var db = await GetDb();
            db.DbContext.AdminLog.AddRange(logs);
            await db.DbContext.SaveChangesAsync();
        }

        protected abstract IQueryable<AdminLog> StartAdminLogsQuery(ServerDbContext db, LogFilter? filter = null);

        private IQueryable<AdminLog> GetAdminLogsQuery(ServerDbContext db, LogFilter? filter = null)
        {
            // Save me from SQLite
            var query = StartAdminLogsQuery(db, filter);

            if (filter == null)
            {
                return query.OrderBy(log => log.Date);
            }

            if (filter.Round != null)
            {
                query = query.Where(log => log.RoundId == filter.Round);
            }

            if (!string.IsNullOrWhiteSpace(filter.PlayerName))
                query = query.Where(log => log.Message.ToLower().Contains(filter.PlayerName.ToLower()));

            if (!string.IsNullOrWhiteSpace(filter.AdminName))
                query = query.Where(log => log.Message.ToLower().Contains(filter.AdminName.ToLower()));

            if (filter.Types != null)
            {
                query = query.Where(log => filter.Types.Contains(log.Type));
            }

            if (filter.Impacts != null)
            {
                query = query.Where(log => filter.Impacts.Contains(log.Impact));
            }

            if (filter.Before != null)
            {
                query = query.Where(log => log.Date < filter.Before);
            }

            if (filter.After != null)
            {
                query = query.Where(log => log.Date > filter.After);
            }

            if (filter.IncludePlayers)
            {
                if (filter.AnyPlayers != null)
                {
                    query = query.Where(log =>
                        log.Players.Any(p => filter.AnyPlayers.Contains(p.PlayerUserId)) ||
                        log.Players.Count == 0 && filter.IncludeNonPlayers);
                }

                if (filter.AllPlayers != null)
                {
                    query = query.Where(log =>
                        log.Players.All(p => filter.AllPlayers.Contains(p.PlayerUserId)) ||
                        log.Players.Count == 0 && filter.IncludeNonPlayers);
                }
            }
            else
            {
                query = query.Where(log => log.Players.Count == 0);
            }

            if (filter.LastLogId != null)
            {
                query = filter.DateOrder switch
                {
                    DateOrder.Ascending => query.Where(log => log.Id > filter.LastLogId),
                    DateOrder.Descending => query.Where(log => log.Id < filter.LastLogId),
                    _ => throw new ArgumentOutOfRangeException(nameof(filter),
                        $"Unknown {nameof(DateOrder)} value {filter.DateOrder}")
                };
            }

            query = filter.DateOrder switch
            {
                DateOrder.Ascending => query.OrderBy(log => log.Date),
                DateOrder.Descending => query.OrderByDescending(log => log.Date),
                _ => throw new ArgumentOutOfRangeException(nameof(filter),
                    $"Unknown {nameof(DateOrder)} value {filter.DateOrder}")
            };

            const int hardLogLimit = 500_000;
            if (filter.Offset > 0)
                query = query.Skip(Math.Min(filter.Offset, hardLogLimit));
            if (filter.Limit != null)
            {
                query = query.Take(Math.Min(filter.Limit.Value, hardLogLimit));
            }
            else
            {
                query = query.Take(hardLogLimit);
            }

            return query;
        }

        public async IAsyncEnumerable<string> GetAdminLogMessages(LogFilter? filter = null)
        {
            await using var db = await GetDb();
            var query = GetAdminLogsQuery(db.DbContext, filter);

            await foreach (var log in query.Select(log => log.Message).AsAsyncEnumerable())
            {
                yield return log;
            }
        }

        public async IAsyncEnumerable<SharedAdminLog> GetAdminLogs(LogFilter? filter = null)
        {
            await using var db = await GetDb();
            var query = GetAdminLogsQuery(db.DbContext, filter);
            query = query.Include(log => log.Players);

            await foreach (var log in query.AsAsyncEnumerable())
            {
                var players = new Guid[log.Players.Count];
                for (var i = 0; i < log.Players.Count; i++)
                {
                    players[i] = log.Players[i].PlayerUserId;
                }

                yield return new SharedAdminLog(log.Id, log.Type, log.Impact, log.Date, log.Message, players);
            }
        }

        public async IAsyncEnumerable<JsonDocument> GetAdminLogsJson(LogFilter? filter = null)
        {
            await using var db = await GetDb();
            var query = GetAdminLogsQuery(db.DbContext, filter);

            await foreach (var json in query.Select(log => log.Json).AsAsyncEnumerable())
            {
                yield return json;
            }
        }

        public async Task<int> CountAdminLogs(int round)
        {
            await using var db = await GetDb();
            return await db.DbContext.AdminLog.CountAsync(log => log.RoundId == round);
        }

        #endregion

        #region Whitelist

        public async Task<bool> GetWhitelistStatusAsync(NetUserId player)
        {
            await using var db = await GetDb();

            return await db.DbContext.Whitelist.AnyAsync(w => w.UserId == player);
        }

        public async Task AddToWhitelistAsync(NetUserId player)
        {
            await using var db = await GetDb();

            db.DbContext.Whitelist.Add(new Whitelist { UserId = player });
            await db.DbContext.SaveChangesAsync();
        }

        public async Task RemoveFromWhitelistAsync(NetUserId player)
        {
            await using var db = await GetDb();
            var entry = await db.DbContext.Whitelist.SingleAsync(w => w.UserId == player);
            db.DbContext.Whitelist.Remove(entry);
            await db.DbContext.SaveChangesAsync();
        }

        // #Misfits Change - Get all whitelisted players joined with player records for CKEY display
        public async Task<List<PlayerRecord>> GetAllWhitelistedPlayersAsync(CancellationToken cancel)
        {
            await using var db = await GetDb();

            var records = await (
                from w in db.DbContext.Whitelist
                join p in db.DbContext.Player on w.UserId equals p.UserId
                orderby p.LastSeenUserName
                select p
            ).ToListAsync(cancel);

            return records.Select(r => MakePlayerRecord(r)!).ToList();
        }

        public async Task<DateTimeOffset?> GetLastReadRules(NetUserId player)
        {
            await using var db = await GetDb();

            return NormalizeDatabaseTime(await db.DbContext.Player
                .Where(dbPlayer => dbPlayer.UserId == player)
                .Select(dbPlayer => dbPlayer.LastReadRules)
                .SingleOrDefaultAsync());
        }

        public async Task SetLastReadRules(NetUserId player, DateTimeOffset date)
        {
            await using var db = await GetDb();

            var dbPlayer = await db.DbContext.Player.Where(dbPlayer => dbPlayer.UserId == player).SingleOrDefaultAsync();
            if (dbPlayer == null)
            {
                return;
            }

            dbPlayer.LastReadRules = date.UtcDateTime;
            await db.DbContext.SaveChangesAsync();
        }

        public async Task<bool> GetBlacklistStatusAsync(NetUserId player)
        {
            await using var db = await GetDb();

            return await db.DbContext.Blacklist.AnyAsync(w => w.UserId == player);
        }

        public async Task AddToBlacklistAsync(NetUserId player)
        {
            await using var db = await GetDb();

            db.DbContext.Blacklist.Add(new Blacklist() { UserId = player });
            await db.DbContext.SaveChangesAsync();
        }

        public async Task RemoveFromBlacklistAsync(NetUserId player)
        {
            await using var db = await GetDb();
            var entry = await db.DbContext.Blacklist.SingleAsync(w => w.UserId == player);
            db.DbContext.Blacklist.Remove(entry);
            await db.DbContext.SaveChangesAsync();
        }

        #endregion

        #region Uploaded Resources Logs

        public async Task AddUploadedResourceLogAsync(NetUserId user, DateTimeOffset date, string path, byte[] data)
        {
            await using var db = await GetDb();

            db.DbContext.UploadedResourceLog.Add(new UploadedResourceLog() { UserId = user, Date = date.UtcDateTime, Path = path, Data = data });
            await db.DbContext.SaveChangesAsync();
        }

        public async Task PurgeUploadedResourceLogAsync(int days)
        {
            await using var db = await GetDb();

            var date = DateTime.UtcNow.Subtract(TimeSpan.FromDays(days));

            await foreach (var log in db.DbContext.UploadedResourceLog
                               .Where(l => date > l.Date)
                               .AsAsyncEnumerable())
            {
                db.DbContext.UploadedResourceLog.Remove(log);
            }

            await db.DbContext.SaveChangesAsync();
        }

        #endregion

        #region Admin Notes

        public virtual async Task<int> AddAdminNote(AdminNote note)
        {
            await using var db = await GetDb();
            db.DbContext.AdminNotes.Add(note);
            await db.DbContext.SaveChangesAsync();
            return note.Id;
        }

        public virtual async Task<int> AddAdminWatchlist(AdminWatchlist watchlist)
        {
            await using var db = await GetDb();
            db.DbContext.AdminWatchlists.Add(watchlist);
            await db.DbContext.SaveChangesAsync();
            return watchlist.Id;
        }

        public virtual async Task<int> AddAdminMessage(AdminMessage message)
        {
            await using var db = await GetDb();
            db.DbContext.AdminMessages.Add(message);
            await db.DbContext.SaveChangesAsync();
            return message.Id;
        }

        public async Task<AdminNoteRecord?> GetAdminNote(int id)
        {
            await using var db = await GetDb();
            var entity = await db.DbContext.AdminNotes
                .Where(note => note.Id == id)
                .Include(note => note.Round)
                .ThenInclude(r => r!.Server)
                .Include(note => note.CreatedBy)
                .Include(note => note.LastEditedBy)
                .Include(note => note.DeletedBy)
                .Include(note => note.Player)
                .SingleOrDefaultAsync();

            return entity == null ? null : MakeAdminNoteRecord(entity);
        }

        private AdminNoteRecord MakeAdminNoteRecord(AdminNote entity)
        {
            return new AdminNoteRecord(
                entity.Id,
                MakeRoundRecord(entity.Round),
                MakePlayerRecord(entity.Player),
                entity.PlaytimeAtNote,
                entity.Message,
                entity.Severity,
                MakePlayerRecord(entity.CreatedBy),
                NormalizeDatabaseTime(entity.CreatedAt),
                MakePlayerRecord(entity.LastEditedBy),
                NormalizeDatabaseTime(entity.LastEditedAt),
                NormalizeDatabaseTime(entity.ExpirationTime),
                entity.Deleted,
                MakePlayerRecord(entity.DeletedBy),
                NormalizeDatabaseTime(entity.DeletedAt),
                entity.Secret);
        }

        public async Task<AdminWatchlistRecord?> GetAdminWatchlist(int id)
        {
            await using var db = await GetDb();
            var entity = await db.DbContext.AdminWatchlists
                .Where(note => note.Id == id)
                .Include(note => note.Round)
                .ThenInclude(r => r!.Server)
                .Include(note => note.CreatedBy)
                .Include(note => note.LastEditedBy)
                .Include(note => note.DeletedBy)
                .Include(note => note.Player)
                .SingleOrDefaultAsync();

            return entity == null ? null : MakeAdminWatchlistRecord(entity);
        }

        public async Task<AdminMessageRecord?> GetAdminMessage(int id)
        {
            await using var db = await GetDb();
            var entity = await db.DbContext.AdminMessages
                .Where(note => note.Id == id)
                .Include(note => note.Round)
                .ThenInclude(r => r!.Server)
                .Include(note => note.CreatedBy)
                .Include(note => note.LastEditedBy)
                .Include(note => note.DeletedBy)
                .Include(note => note.Player)
                .SingleOrDefaultAsync();

            return entity == null ? null : MakeAdminMessageRecord(entity);
        }

        private AdminMessageRecord MakeAdminMessageRecord(AdminMessage entity)
        {
            return new AdminMessageRecord(
                entity.Id,
                MakeRoundRecord(entity.Round),
                MakePlayerRecord(entity.Player),
                entity.PlaytimeAtNote,
                entity.Message,
                MakePlayerRecord(entity.CreatedBy),
                NormalizeDatabaseTime(entity.CreatedAt),
                MakePlayerRecord(entity.LastEditedBy),
                NormalizeDatabaseTime(entity.LastEditedAt),
                NormalizeDatabaseTime(entity.ExpirationTime),
                entity.Deleted,
                MakePlayerRecord(entity.DeletedBy),
                NormalizeDatabaseTime(entity.DeletedAt),
                entity.Seen,
                entity.Dismissed);
        }

        public async Task<ServerBanNoteRecord?> GetServerBanAsNoteAsync(int id)
        {
            await using var db = await GetDb();

            var ban = await db.DbContext.Ban
                .Include(ban => ban.Unban)
                .Include(ban => ban.Round)
                .ThenInclude(r => r!.Server)
                .Include(ban => ban.CreatedBy)
                .Include(ban => ban.LastEditedBy)
                .Include(ban => ban.Unban)
                .SingleOrDefaultAsync(b => b.Id == id);

            if (ban is null)
                return null;

            var player = await db.DbContext.Player.SingleOrDefaultAsync(p => p.UserId == ban.PlayerUserId);
            return new ServerBanNoteRecord(
                ban.Id,
                MakeRoundRecord(ban.Round),
                MakePlayerRecord(player),
                ban.PlaytimeAtNote,
                ban.Reason,
                ban.Severity,
                MakePlayerRecord(ban.CreatedBy),
                ban.BanTime,
                MakePlayerRecord(ban.LastEditedBy),
                ban.LastEditedAt,
                ban.ExpirationTime,
                ban.Hidden,
                MakePlayerRecord(ban.Unban?.UnbanningAdmin == null
                    ? null
                    : await db.DbContext.Player.SingleOrDefaultAsync(p =>
                        p.UserId == ban.Unban.UnbanningAdmin.Value)),
                ban.Unban?.UnbanTime);
        }

        public async Task<ServerRoleBanNoteRecord?> GetServerRoleBanAsNoteAsync(int id)
        {
            await using var db = await GetDb();

            var ban = await db.DbContext.RoleBan
                .Include(ban => ban.Unban)
                .Include(ban => ban.Round)
                .ThenInclude(r => r!.Server)
                .Include(ban => ban.CreatedBy)
                .Include(ban => ban.LastEditedBy)
                .Include(ban => ban.Unban)
                .SingleOrDefaultAsync(b => b.Id == id);

            if (ban is null)
                return null;

            var player = await db.DbContext.Player.SingleOrDefaultAsync(p => p.UserId == ban.PlayerUserId);
            var unbanningAdmin =
                ban.Unban is null
                ? null
                : await db.DbContext.Player.SingleOrDefaultAsync(b => b.UserId == ban.Unban.UnbanningAdmin);

            return new ServerRoleBanNoteRecord(
                ban.Id,
                MakeRoundRecord(ban.Round),
                MakePlayerRecord(player),
                ban.PlaytimeAtNote,
                ban.Reason,
                ban.Severity,
                MakePlayerRecord(ban.CreatedBy),
                ban.BanTime,
                MakePlayerRecord(ban.LastEditedBy),
                ban.LastEditedAt,
                ban.ExpirationTime,
                ban.Hidden,
                new [] { ban.RoleId.Replace(BanManager.JobPrefix, null) },
                MakePlayerRecord(unbanningAdmin),
                ban.Unban?.UnbanTime);
        }

        public async Task<List<IAdminRemarksRecord>> GetAllAdminRemarks(Guid player)
        {
            await using var db = await GetDb();
            List<IAdminRemarksRecord> notes = new();
            notes.AddRange(
                (await (from note in db.DbContext.AdminNotes
                        where note.PlayerUserId == player &&
                              !note.Deleted &&
                              (note.ExpirationTime == null || DateTime.UtcNow < note.ExpirationTime)
                        select note)
                    .Include(note => note.Round)
                    .ThenInclude(r => r!.Server)
                    .Include(note => note.CreatedBy)
                    .Include(note => note.LastEditedBy)
                    .Include(note => note.Player)
                    .ToListAsync()).Select(MakeAdminNoteRecord));
            notes.AddRange(await GetActiveWatchlistsImpl(db, player));
            notes.AddRange(await GetMessagesImpl(db, player));
            notes.AddRange(await GetServerBansAsNotesForUser(db, player));
            notes.AddRange(await GetGroupedServerRoleBansAsNotesForUser(db, player));
            return notes;
        }
        public async Task EditAdminNote(int id, string message, NoteSeverity severity, bool secret, Guid editedBy, DateTimeOffset editedAt, DateTimeOffset? expiryTime)
        {
            await using var db = await GetDb();

            var note = await db.DbContext.AdminNotes.Where(note => note.Id == id).SingleAsync();
            note.Message = message;
            note.Severity = severity;
            note.Secret = secret;
            note.LastEditedById = editedBy;
            note.LastEditedAt = editedAt.UtcDateTime;
            note.ExpirationTime = expiryTime?.UtcDateTime;

            await db.DbContext.SaveChangesAsync();
        }

        public async Task EditAdminWatchlist(int id, string message, Guid editedBy, DateTimeOffset editedAt, DateTimeOffset? expiryTime)
        {
            await using var db = await GetDb();

            var note = await db.DbContext.AdminWatchlists.Where(note => note.Id == id).SingleAsync();
            note.Message = message;
            note.LastEditedById = editedBy;
            note.LastEditedAt = editedAt.UtcDateTime;
            note.ExpirationTime = expiryTime?.UtcDateTime;

            await db.DbContext.SaveChangesAsync();
        }

        public async Task EditAdminMessage(int id, string message, Guid editedBy, DateTimeOffset editedAt, DateTimeOffset? expiryTime)
        {
            await using var db = await GetDb();

            var note = await db.DbContext.AdminMessages.Where(note => note.Id == id).SingleAsync();
            note.Message = message;
            note.LastEditedById = editedBy;
            note.LastEditedAt = editedAt.UtcDateTime;
            note.ExpirationTime = expiryTime?.UtcDateTime;

            await db.DbContext.SaveChangesAsync();
        }

        public async Task DeleteAdminNote(int id, Guid deletedBy, DateTimeOffset deletedAt)
        {
            await using var db = await GetDb();

            var note = await db.DbContext.AdminNotes.Where(note => note.Id == id).SingleAsync();

            note.Deleted = true;
            note.DeletedById = deletedBy;
            note.DeletedAt = deletedAt.UtcDateTime;

            await db.DbContext.SaveChangesAsync();
        }

        public async Task DeleteAdminWatchlist(int id, Guid deletedBy, DateTimeOffset deletedAt)
        {
            await using var db = await GetDb();

            var watchlist = await db.DbContext.AdminWatchlists.Where(note => note.Id == id).SingleAsync();

            watchlist.Deleted = true;
            watchlist.DeletedById = deletedBy;
            watchlist.DeletedAt = deletedAt.UtcDateTime;

            await db.DbContext.SaveChangesAsync();
        }

        public async Task DeleteAdminMessage(int id, Guid deletedBy, DateTimeOffset deletedAt)
        {
            await using var db = await GetDb();

            var message = await db.DbContext.AdminMessages.Where(note => note.Id == id).SingleAsync();

            message.Deleted = true;
            message.DeletedById = deletedBy;
            message.DeletedAt = deletedAt.UtcDateTime;

            await db.DbContext.SaveChangesAsync();
        }

        public async Task HideServerBanFromNotes(int id, Guid deletedBy, DateTimeOffset deletedAt)
        {
            await using var db = await GetDb();

            var ban = await db.DbContext.Ban.Where(ban => ban.Id == id).SingleAsync();

            ban.Hidden = true;
            ban.LastEditedById = deletedBy;
            ban.LastEditedAt = deletedAt.UtcDateTime;

            await db.DbContext.SaveChangesAsync();
        }

        public async Task HideServerRoleBanFromNotes(int id, Guid deletedBy, DateTimeOffset deletedAt)
        {
            await using var db = await GetDb();

            var roleBan = await db.DbContext.RoleBan.Where(roleBan => roleBan.Id == id).SingleAsync();

            roleBan.Hidden = true;
            roleBan.LastEditedById = deletedBy;
            roleBan.LastEditedAt = deletedAt.UtcDateTime;

            await db.DbContext.SaveChangesAsync();
        }

        public async Task<List<IAdminRemarksRecord>> GetVisibleAdminRemarks(Guid player)
        {
            await using var db = await GetDb();
            List<IAdminRemarksRecord> notesCol = new();
            notesCol.AddRange(
                (await (from note in db.DbContext.AdminNotes
                        where note.PlayerUserId == player &&
                              !note.Secret &&
                              !note.Deleted &&
                              (note.ExpirationTime == null || DateTime.UtcNow < note.ExpirationTime)
                        select note)
                    .Include(note => note.Round)
                    .ThenInclude(r => r!.Server)
                    .Include(note => note.CreatedBy)
                    .Include(note => note.Player)
                    .ToListAsync()).Select(MakeAdminNoteRecord));
            notesCol.AddRange(await GetMessagesImpl(db, player));
            notesCol.AddRange(await GetServerBansAsNotesForUser(db, player));
            notesCol.AddRange(await GetGroupedServerRoleBansAsNotesForUser(db, player));
            return notesCol;
        }

        public async Task<List<AdminWatchlistRecord>> GetActiveWatchlists(Guid player)
        {
            await using var db = await GetDb();
            return await GetActiveWatchlistsImpl(db, player);
        }

        protected async Task<List<AdminWatchlistRecord>> GetActiveWatchlistsImpl(DbGuard db, Guid player)
        {
            var entities = await (from watchlist in db.DbContext.AdminWatchlists
                          where watchlist.PlayerUserId == player &&
                                !watchlist.Deleted &&
                                (watchlist.ExpirationTime == null || DateTime.UtcNow < watchlist.ExpirationTime)
                          select watchlist)
                .Include(note => note.Round)
                .ThenInclude(r => r!.Server)
                .Include(note => note.CreatedBy)
                .Include(note => note.LastEditedBy)
                .Include(note => note.Player)
                .ToListAsync();

            return entities.Select(MakeAdminWatchlistRecord).ToList();
        }

        private AdminWatchlistRecord MakeAdminWatchlistRecord(AdminWatchlist entity)
        {
            return new AdminWatchlistRecord(entity.Id, MakeRoundRecord(entity.Round), MakePlayerRecord(entity.Player), entity.PlaytimeAtNote, entity.Message, MakePlayerRecord(entity.CreatedBy), NormalizeDatabaseTime(entity.CreatedAt), MakePlayerRecord(entity.LastEditedBy), NormalizeDatabaseTime(entity.LastEditedAt), NormalizeDatabaseTime(entity.ExpirationTime), entity.Deleted, MakePlayerRecord(entity.DeletedBy), NormalizeDatabaseTime(entity.DeletedAt));
        }

        public async Task<List<AdminMessageRecord>> GetMessages(Guid player)
        {
            await using var db = await GetDb();
            return await GetMessagesImpl(db, player);
        }

        protected async Task<List<AdminMessageRecord>> GetMessagesImpl(DbGuard db, Guid player)
        {
            var entities = await (from message in db.DbContext.AdminMessages
                        where message.PlayerUserId == player && !message.Deleted &&
                              (message.ExpirationTime == null || DateTime.UtcNow < message.ExpirationTime)
                        select message).Include(note => note.Round)
                    .ThenInclude(r => r!.Server)
                    .Include(note => note.CreatedBy)
                    .Include(note => note.LastEditedBy)
                    .Include(note => note.Player)
                    .ToListAsync();

            return entities.Select(MakeAdminMessageRecord).ToList();
        }

        public async Task MarkMessageAsSeen(int id, bool dismissedToo)
        {
            await using var db = await GetDb();
            var message = await db.DbContext.AdminMessages.SingleAsync(m => m.Id == id);
            message.Seen = true;
            if (dismissedToo)
                message.Dismissed = true;
            await db.DbContext.SaveChangesAsync();
        }

        // These two are here because they get converted into notes later
        protected async Task<List<ServerBanNoteRecord>> GetServerBansAsNotesForUser(DbGuard db, Guid user)
        {
            // You can't group queries, as player will not always exist. When it doesn't, the
            // whole query returns nothing
            var player = await db.DbContext.Player.SingleOrDefaultAsync(p => p.UserId == user);
            var bans = await db.DbContext.Ban
                .Where(ban => ban.PlayerUserId == user && !ban.Hidden)
                .Include(ban => ban.Unban)
                .Include(ban => ban.Round)
                .ThenInclude(r => r!.Server)
                .Include(ban => ban.CreatedBy)
                .Include(ban => ban.LastEditedBy)
                .Include(ban => ban.Unban)
                .ToArrayAsync();

            var banNotes = new List<ServerBanNoteRecord>();
            foreach (var ban in bans)
            {
                var banNote = new ServerBanNoteRecord(
                    ban.Id,
                    MakeRoundRecord(ban.Round),
                    MakePlayerRecord(player),
                    ban.PlaytimeAtNote,
                    ban.Reason,
                    ban.Severity,
                    MakePlayerRecord(ban.CreatedBy),
                    NormalizeDatabaseTime(ban.BanTime),
                    MakePlayerRecord(ban.LastEditedBy),
                    NormalizeDatabaseTime(ban.LastEditedAt),
                    NormalizeDatabaseTime(ban.ExpirationTime),
                    ban.Hidden,
                    MakePlayerRecord(ban.Unban?.UnbanningAdmin == null
                        ? null
                        : await db.DbContext.Player.SingleOrDefaultAsync(
                            p => p.UserId == ban.Unban.UnbanningAdmin.Value)),
                    NormalizeDatabaseTime(ban.Unban?.UnbanTime));

                banNotes.Add(banNote);
            }

            return banNotes;
        }

        protected async Task<List<ServerRoleBanNoteRecord>> GetGroupedServerRoleBansAsNotesForUser(DbGuard db, Guid user)
        {
            // Server side query
            var bansQuery = await db.DbContext.RoleBan
                .Where(ban => ban.PlayerUserId == user && !ban.Hidden)
                .Include(ban => ban.Unban)
                .Include(ban => ban.Round)
                .ThenInclude(r => r!.Server)
                .Include(ban => ban.CreatedBy)
                .Include(ban => ban.LastEditedBy)
                .Include(ban => ban.Unban)
                .ToArrayAsync();

            // Client side query, as EF can't do groups yet
            var bansEnumerable = bansQuery
                    .GroupBy(ban => new { ban.BanTime, CreatedBy = (Player?) ban.CreatedBy, ban.Reason, Unbanned = ban.Unban == null })
                    .Select(banGroup => banGroup)
                    .ToArray();

            List<ServerRoleBanNoteRecord> bans = new();
            var player = await db.DbContext.Player.SingleOrDefaultAsync(p => p.UserId == user);
            foreach (var banGroup in bansEnumerable)
            {
                var firstBan = banGroup.First();
                Player? unbanningAdmin = null;

                if (firstBan.Unban?.UnbanningAdmin is not null)
                    unbanningAdmin = await db.DbContext.Player.SingleOrDefaultAsync(p => p.UserId == firstBan.Unban.UnbanningAdmin.Value);

                bans.Add(new ServerRoleBanNoteRecord(
                    firstBan.Id,
                    MakeRoundRecord(firstBan.Round),
                    MakePlayerRecord(player),
                    firstBan.PlaytimeAtNote,
                    firstBan.Reason,
                    firstBan.Severity,
                    MakePlayerRecord(firstBan.CreatedBy),
                    NormalizeDatabaseTime(firstBan.BanTime),
                    MakePlayerRecord(firstBan.LastEditedBy),
                    NormalizeDatabaseTime(firstBan.LastEditedAt),
                    NormalizeDatabaseTime(firstBan.ExpirationTime),
                    firstBan.Hidden,
                    banGroup.Select(ban => ban.RoleId.Replace(BanManager.JobPrefix, null)).ToArray(),
                    MakePlayerRecord(unbanningAdmin),
                    NormalizeDatabaseTime(firstBan.Unban?.UnbanTime)));
            }

            return bans;
        }

        #endregion

        // SQLite returns DateTime as Kind=Unspecified, Npgsql actually knows for sure it's Kind=Utc.
        // Normalize DateTimes here so they're always Utc. Thanks.
        protected abstract DateTime NormalizeDatabaseTime(DateTime time);

        [return: NotNullIfNotNull(nameof(time))]
        protected DateTime? NormalizeDatabaseTime(DateTime? time)
        {
            return time != null ? NormalizeDatabaseTime(time.Value) : time;
        }

        public async Task<bool> HasPendingModelChanges()
        {
            await using var db = await GetDb();
            return db.DbContext.Database.HasPendingModelChanges();
        }

        protected abstract Task<DbGuard> GetDb(
            CancellationToken cancel = default,
            [CallerMemberName] string? name = null);

        protected void LogDbOp(string? name)
        {
            _opsLog.Verbose($"Running DB operation: {name ?? "unknown"}");
        }

        protected abstract class DbGuard : IAsyncDisposable
        {
            public abstract ServerDbContext DbContext { get; }

            public abstract ValueTask DisposeAsync();
        }

        #region Job Whitelists

        public async Task<bool> AddJobWhitelist(Guid player, ProtoId<JobPrototype> job)
        {
            await using var db = await GetDb();
            var exists = await db.DbContext.RoleWhitelists
                .Where(w => w.PlayerUserId == player)
                .Where(w => w.RoleId == job.Id)
                .AnyAsync();

            if (exists)
                return false;

            var whitelist = new RoleWhitelist
            {
                PlayerUserId = player,
                RoleId = job
            };
            db.DbContext.RoleWhitelists.Add(whitelist);
            await db.DbContext.SaveChangesAsync();
            return true;
        }

        public async Task<List<string>> GetJobWhitelists(Guid player, CancellationToken cancel)
        {
            await using var db = await GetDb(cancel);
            return await db.DbContext.RoleWhitelists
                .Where(w => w.PlayerUserId == player)
                .Select(w => w.RoleId)
                .ToListAsync(cancellationToken: cancel);
        }

        public async Task<bool> IsJobWhitelisted(Guid player, ProtoId<JobPrototype> job)
        {
            await using var db = await GetDb();
            return await db.DbContext.RoleWhitelists
                .Where(w => w.PlayerUserId == player)
                .Where(w => w.RoleId == job.Id)
                .AnyAsync();
        }

        public async Task<bool> RemoveJobWhitelist(Guid player, ProtoId<JobPrototype> job)
        {
            await using var db = await GetDb();
            var entry = await db.DbContext.RoleWhitelists
                .Where(w => w.PlayerUserId == player)
                .Where(w => w.RoleId == job.Id)
                .SingleOrDefaultAsync();

            if (entry == null)
                return false;

            db.DbContext.RoleWhitelists.Remove(entry);
            await db.DbContext.SaveChangesAsync();
            return true;
        }

        // #Cythisiax Added - Faction roster: list every player holding any of the given job
        // whitelists, with their last seen username, for the faction lead's roster GUI.
        public async Task<List<JobWhitelistHolder>> GetJobWhitelistHolders(
            IReadOnlyCollection<string> roles,
            CancellationToken cancel)
        {
            await using var db = await GetDb(cancel);
            var roleList = roles.ToList();
            var rows = await db.DbContext.RoleWhitelists
                .Where(w => roleList.Contains(w.RoleId))
                .Select(w => new { w.PlayerUserId, w.Player.LastSeenUserName, w.RoleId })
                .ToListAsync(cancel);

            return rows
                .Select(r => new JobWhitelistHolder(r.PlayerUserId, r.LastSeenUserName, r.RoleId))
                .ToList();
        }

        #endregion

        // #Misfits Change - Persistent currency

        #region Currency

        public async Task<CharacterCurrency?> GetCharacterCurrencyAsync(
            Guid playerId, string characterName, CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);

            return await db.DbContext.CharacterCurrency
                .Where(c => c.PlayerId == playerId && c.CharacterName == characterName)
                .SingleOrDefaultAsync(cancel);
        }

        public async Task UpsertCharacterCurrencyAsync(
            Guid playerId, string characterName, int bottlecaps,
            int ncrDollars = 0, int silver = 0, int gold = 0, int legionDenarii = 0, int prewarMoney = 0)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.CharacterCurrency
                .Where(c => c.PlayerId == playerId && c.CharacterName == characterName)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                existing.Bottlecaps = bottlecaps;
                existing.NcrDollars = ncrDollars; // #Cythisiax Add
                existing.Silver = silver; // #Cythisiax Add
                existing.Gold = gold; // #Cythisiax Add
                existing.LegionDenarii = legionDenarii; // #Tytos Add, i tire of this ncr favoritism
                existing.PrewarMoney = prewarMoney; // #Tytos Add
            }
            else
            {
                db.DbContext.CharacterCurrency.Add(new CharacterCurrency
                {
                    PlayerId = playerId,
                    CharacterName = characterName,
                    Bottlecaps = bottlecaps,
                    NcrDollars = ncrDollars, // #Cythisiax Add
                    Silver = silver, // #Cythisiax Add
                    Gold = gold, // #Cythisiax Add
                    LegionDenarii = legionDenarii, // #Tytos add
                    PrewarMoney = prewarMoney, // #Tytos add
                });
            }

            await db.DbContext.SaveChangesAsync();
        }

        #endregion

        // #Misfits Change - Persistent player data

        #region PlayerData

        public async Task<CharacterPlayerData?> GetCharacterPlayerDataAsync(
            Guid playerId, string characterName, CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);

            return await db.DbContext.CharacterPlayerData
                .Where(c => c.PlayerId == playerId && c.CharacterName == characterName)
                .SingleOrDefaultAsync(cancel);
        }

        public async Task UpsertCharacterPlayerDataAsync(CharacterPlayerData data)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.CharacterPlayerData
                .Where(c => c.PlayerId == data.PlayerId && c.CharacterName == data.CharacterName)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                existing.Strength = data.Strength;
                existing.Perception = data.Perception;
                existing.Endurance = data.Endurance;
                existing.Charisma = data.Charisma;
                existing.Intelligence = data.Intelligence;
                existing.Agility = data.Agility;
                existing.Luck = data.Luck;
                existing.MobKills = data.MobKills;
                existing.Deaths = data.Deaths;
                existing.RoundsPlayed = data.RoundsPlayed;
                existing.StatsConfirmed = data.StatsConfirmed;
                existing.HistoryLog = data.HistoryLog;
            }
            else
            {
                db.DbContext.CharacterPlayerData.Add(data);
            }

            await db.DbContext.SaveChangesAsync();
        }

        #endregion

        // #Cythisiax Added - Faction rank: per-character held/granted rank rows

        #region FactionRank

        public async Task<List<FactionCharacterRank>> GetFactionCharacterRanksAsync(
            Guid playerId, string characterName, CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);

            return await db.DbContext.FactionCharacterRank
                .Where(r => r.PlayerId == playerId && r.CharacterName == characterName)
                .ToListAsync(cancel);
        }

        public async Task UpsertFactionCharacterRankAsync(FactionCharacterRank data)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.FactionCharacterRank
                .Where(r => r.PlayerId == data.PlayerId && r.CharacterName == data.CharacterName && r.Ladder == data.Ladder)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                existing.HeldRank = data.HeldRank;
                existing.GrantedRank = data.GrantedRank;
                existing.GrantCapped = data.GrantCapped;
            }
            else
            {
                db.DbContext.FactionCharacterRank.Add(new FactionCharacterRank
                {
                    PlayerId = data.PlayerId,
                    CharacterName = data.CharacterName,
                    Ladder = data.Ladder,
                    HeldRank = data.HeldRank,
                    GrantedRank = data.GrantedRank,
                    GrantCapped = data.GrantCapped,
                });
            }

            await db.DbContext.SaveChangesAsync();
        }

        // #Cythisiax Added - custom loadout kit, one per character per job
        public async Task<FactionCharacterKit?> GetFactionCharacterKitAsync(
            Guid playerId, string characterName, string job, CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);

            return await db.DbContext.FactionCharacterKit
                .SingleOrDefaultAsync(k => k.PlayerId == playerId && k.CharacterName == characterName && k.Job == job, cancel);
        }

        // #Cythisiax Added - custom loadout kit
        public async Task UpsertFactionCharacterKitAsync(FactionCharacterKit data)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.FactionCharacterKit
                .SingleOrDefaultAsync(k => k.PlayerId == data.PlayerId && k.CharacterName == data.CharacterName && k.Job == data.Job);

            if (existing != null)
            {
                existing.Items = data.Items;
            }
            else
            {
                db.DbContext.FactionCharacterKit.Add(new FactionCharacterKit
                {
                    PlayerId = data.PlayerId,
                    CharacterName = data.CharacterName,
                    Job = data.Job,
                    Items = data.Items,
                });
            }

            await db.DbContext.SaveChangesAsync();
        }

        #endregion

        // #Misfits Change - Persistent entities, tiles, decals

        #region PersistentSpawn

        public async Task<List<PersistentEntity>> GetAllPersistentEntitiesAsync(CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);
            return await db.DbContext.PersistentEntity.ToListAsync(cancel);
        }

        public async Task UpsertPersistentEntityAsync(PersistentEntity entity)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.PersistentEntity
                .Where(e => e.PersistenceId == entity.PersistenceId)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                existing.PrototypeId = entity.PrototypeId;
                existing.X = entity.X;
                existing.Y = entity.Y;
                existing.RotationDegrees = entity.RotationDegrees;
                existing.SpawnedBy = entity.SpawnedBy;
            }
            else
            {
                db.DbContext.PersistentEntity.Add(entity);
            }

            await db.DbContext.SaveChangesAsync();
        }

        public async Task RemovePersistentEntityAsync(string persistenceId)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.PersistentEntity
                .Where(e => e.PersistenceId == persistenceId)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                db.DbContext.PersistentEntity.Remove(existing);
                await db.DbContext.SaveChangesAsync();
            }
        }

        public async Task<List<PersistentTile>> GetAllPersistentTilesAsync(CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);
            return await db.DbContext.PersistentTile.ToListAsync(cancel);
        }

        public async Task UpsertPersistentTileAsync(PersistentTile tile)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.PersistentTile
                .Where(t => t.PersistenceId == tile.PersistenceId)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                existing.TileDefName = tile.TileDefName;
                existing.X = tile.X;
                existing.Y = tile.Y;
                existing.RotationMirroring = tile.RotationMirroring;
                existing.SpawnedBy = tile.SpawnedBy;
            }
            else
            {
                db.DbContext.PersistentTile.Add(tile);
            }

            await db.DbContext.SaveChangesAsync();
        }

        public async Task RemovePersistentTileAsync(string persistenceId)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.PersistentTile
                .Where(t => t.PersistenceId == persistenceId)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                db.DbContext.PersistentTile.Remove(existing);
                await db.DbContext.SaveChangesAsync();
            }
        }

        public async Task RemovePersistentTilesAsync(IEnumerable<string> persistenceIds)
        {
            await using var db = await GetDb();
            var idList = persistenceIds.ToList();

            var toRemove = await db.DbContext.PersistentTile
                .Where(t => idList.Contains(t.PersistenceId))
                .ToListAsync();

            if (toRemove.Count > 0)
            {
                db.DbContext.PersistentTile.RemoveRange(toRemove);
                await db.DbContext.SaveChangesAsync();
            }
        }

        public async Task<List<PersistentDecal>> GetAllPersistentDecalsAsync(CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);
            return await db.DbContext.PersistentDecal.ToListAsync(cancel);
        }

        public async Task UpsertPersistentDecalAsync(PersistentDecal decal)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.PersistentDecal
                .Where(d => d.PersistenceId == decal.PersistenceId)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                existing.DecalId = decal.DecalId;
                existing.X = decal.X;
                existing.Y = decal.Y;
                existing.Rotation = decal.Rotation;
                existing.ColorArgb = decal.ColorArgb;
                existing.ZIndex = decal.ZIndex;
                existing.Cleanable = decal.Cleanable;
                existing.SpawnedBy = decal.SpawnedBy;
            }
            else
            {
                db.DbContext.PersistentDecal.Add(decal);
            }

            await db.DbContext.SaveChangesAsync();
        }

        public async Task RemovePersistentDecalsAsync(IEnumerable<string> persistenceIds)
        {
            await using var db = await GetDb();
            var idList = persistenceIds.ToList();

            var toRemove = await db.DbContext.PersistentDecal
                .Where(d => idList.Contains(d.PersistenceId))
                .ToListAsync();

            if (toRemove.Count > 0)
            {
                db.DbContext.PersistentDecal.RemoveRange(toRemove);
                await db.DbContext.SaveChangesAsync();
            }
        }

        #endregion

        // #Misfits Change - Persistent ATM placements

        #region AtmPlacements

        public async Task<List<AtmPlacement>> GetAllAtmPlacementsAsync(CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);
            return await db.DbContext.AtmPlacement.ToListAsync(cancel);
        }

        public async Task UpsertAtmPlacementAsync(AtmPlacement placement)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.AtmPlacement
                .Where(a => a.PlacementKey == placement.PlacementKey)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                existing.PrototypeId = placement.PrototypeId;
                existing.MapName = placement.MapName;
                existing.TileX = placement.TileX;
                existing.TileY = placement.TileY;
            }
            else
            {
                db.DbContext.AtmPlacement.Add(placement);
            }

            await db.DbContext.SaveChangesAsync();
        }

        public async Task RemoveAtmPlacementAsync(string placementKey)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.AtmPlacement
                .Where(a => a.PlacementKey == placementKey)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                db.DbContext.AtmPlacement.Remove(existing);
                await db.DbContext.SaveChangesAsync();
            }
        }

        #endregion

        // #Misfits Change - Persistent admin help ticket audit log (append-only, cross-round)

        #region HelpTicketAuditLog

        public async Task AddHelpTicketEventAsync(HelpTicketEvent ticketEvent)
        {
            await using var db = await GetDb();
            db.DbContext.HelpTicketEvent.Add(ticketEvent);
            await db.DbContext.SaveChangesAsync();
        }

        // #Misfits Change - extended audit log query with optional filters (player name, admin name/id, date range)
        public async Task<(List<HelpTicketEvent> Events, int TotalCount)> GetHelpTicketEventsAsync(
            Guid? playerId = null,
            int limit = 100,
            int offset = 0,
            string? playerName = null,
            string? adminName = null,
            Guid? adminId = null,
            DateTime? startDate = null,
            DateTime? endDate = null,
            CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);

            var query = db.DbContext.HelpTicketEvent.AsQueryable();

            // #Misfits Add - original filter (for backward compatibility)
            if (playerId.HasValue)
                query = query.Where(e => e.PlayerId == playerId.Value);

            // #Misfits Add - partial player name match (case-insensitive)
            if (!string.IsNullOrWhiteSpace(playerName))
            {
                var lower = playerName.ToLower();
                query = query.Where(e => e.PlayerName.ToLower().Contains(lower));
            }

            // #Misfits Add - partial admin name match (case-insensitive)
            if (!string.IsNullOrWhiteSpace(adminName))
            {
                var lower = adminName.ToLower();
                query = query.Where(e => e.AdminName != null && e.AdminName.ToLower().Contains(lower));
            }

            // #Misfits Add - exact admin ID match
            if (adminId.HasValue)
                query = query.Where(e => e.AdminId == adminId.Value);

            // #Misfits Add - date range filters (UTC)
            if (startDate.HasValue)
                query = query.Where(e => e.OccurredAt >= startDate.Value.ToUniversalTime());
            if (endDate.HasValue)
                query = query.Where(e => e.OccurredAt <= endDate.Value.ToUniversalTime());

            var total = await query.CountAsync(cancel);

            var events = await query
                .OrderByDescending(e => e.OccurredAt)
                .Skip(offset)
                .Take(limit)
                .ToListAsync(cancel);

            return (events, total);
        }

        // #Misfits Add - admin statistics query: counts of resolved/claimed ticket actions per admin, split by ticket type
        // #Misfits Change - groups by TicketType too; also returns a TicketPeriodSummary for the overall % answered row
        public async Task<(List<AdminStatEntry> Stats, TicketPeriodSummary Summary)> GetAdminStatisticsAsync(
            DateTime? startDate = null,
            DateTime? endDate = null,
            CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);

            // Admin-action events only (AdminId set = a human acted on the ticket)
            var adminQuery = db.DbContext.HelpTicketEvent
                .Where(e => e.AdminId != null && e.AdminName != null)
                .AsQueryable();

            // All events for the summary (Created / Resolved / AutoResolved counts regardless of actor)
            var allQuery = db.DbContext.HelpTicketEvent.AsQueryable();

            if (startDate.HasValue)
            {
                var utcStart = startDate.Value.ToUniversalTime();
                adminQuery = adminQuery.Where(e => e.OccurredAt >= utcStart);
                allQuery   = allQuery.Where(e => e.OccurredAt >= utcStart);
            }
            if (endDate.HasValue)
            {
                var utcEnd = endDate.Value.ToUniversalTime();
                adminQuery = adminQuery.Where(e => e.OccurredAt <= utcEnd);
                allQuery   = allQuery.Where(e => e.OccurredAt <= utcEnd);
            }

            // #Misfits Fix - EF Core cannot translate GroupBy+conditional Count to SQL; materialize first.
            // Now includes TicketType so AHELP and MHELP produce separate rows per admin.
            var adminEvents = await adminQuery
                .Select(e => new { e.AdminId, e.AdminName, e.EventType, e.TicketType })
                .ToListAsync(cancel);

            var stats = adminEvents
                .GroupBy(e => new { e.AdminId, e.AdminName, e.TicketType })
                .Select(g => new AdminStatEntry(
                    g.Key.AdminName!,
                    g.Key.AdminId!.Value,
                    g.Count(e => e.EventType == (int)HelpTicketEventType.Resolved),
                    g.Count(e => e.EventType == (int)HelpTicketEventType.Claimed),
                    (HelpTicketType) g.Key.TicketType
                ))
                .OrderByDescending(s => s.ResolvedCount)
                .ToList();

            // Period summary: Created and Answered (Resolved + AutoResolved) counts per ticket type
            var summaryEvents = await allQuery
                .Where(e => e.EventType == (int)HelpTicketEventType.Created
                         || e.EventType == (int)HelpTicketEventType.Resolved
                         || e.EventType == (int)HelpTicketEventType.AutoResolved)
                .Select(e => new { e.EventType, e.TicketType })
                .ToListAsync(cancel);

            var ahelpType        = (int)HelpTicketType.AdminHelp;
            var mhelpType        = (int)HelpTicketType.MentorHelp;
            var createdEvt       = (int)HelpTicketEventType.Created;
            var resolvedEvt      = (int)HelpTicketEventType.Resolved;
            var autoResolvedEvt  = (int)HelpTicketEventType.AutoResolved;

            var summary = new TicketPeriodSummary
            {
                AdminHelpCreated   = summaryEvents.Count(e => e.TicketType == ahelpType && e.EventType == createdEvt),
                AdminHelpAnswered  = summaryEvents.Count(e => e.TicketType == ahelpType && (e.EventType == resolvedEvt || e.EventType == autoResolvedEvt)),
                MentorHelpCreated  = summaryEvents.Count(e => e.TicketType == mhelpType && e.EventType == createdEvt),
                MentorHelpAnswered = summaryEvents.Count(e => e.TicketType == mhelpType && (e.EventType == resolvedEvt || e.EventType == autoResolvedEvt)),
            };

            return (stats, summary);
        }

        // #Misfits Add — persist / retrieve individual bwoink/mhelp chat messages
        public async Task AddHelpTicketMessageAsync(HelpTicketMessage message)
        {
            await using var db = await GetDb();
            db.DbContext.HelpTicketMessage.Add(message);
            await db.DbContext.SaveChangesAsync();
        }

        public async Task<List<HelpTicketMessage>> GetHelpTicketMessagesAsync(
            int ticketId, int ticketType, Guid playerId, CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);

            return await db.DbContext.HelpTicketMessage
                .Where(m => m.TicketId == ticketId && m.TicketType == ticketType && m.PlayerId == playerId)
                .OrderBy(m => m.SentAt)
                .ToListAsync(cancel);
        }

        #endregion

        // #Misfits Add - Supporter management

        #region Supporter

        public async Task<List<Supporter>> GetAllSupportersAsync(CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);
            return await db.DbContext.Supporter.ToListAsync(cancel);
        }

        public async Task UpsertSupporterAsync(Guid userId, string username, string? title, string? nameColor, int tier = 0)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.Supporter
                .Where(s => s.UserId == userId)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                existing.Username = username;
                existing.Title = title;
                existing.NameColor = nameColor;
                existing.Tier = tier; // #Cythisiax Added - persist Patreon tier
            }
            else
            {
                db.DbContext.Supporter.Add(new Supporter
                {
                    UserId = userId,
                    Username = username,
                    Title = title,
                    NameColor = nameColor,
                    Tier = tier, // #Cythisiax Added - persist Patreon tier
                });
            }

            await db.DbContext.SaveChangesAsync();
        }

        public async Task RemoveSupporterAsync(Guid userId)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.Supporter
                .Where(s => s.UserId == userId)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                db.DbContext.Supporter.Remove(existing);
                await db.DbContext.SaveChangesAsync();
            }
        }

        #endregion

        // #Cythisiax Add - Free market persistence

        #region Market

        public async Task<List<MarketListing>> GetActiveMarketListingsAsync(CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);
            return await db.DbContext.MarketListing
                .Where(l => l.Status == "Active")
                .ToListAsync(cancel);
        }

        public async Task<MarketListing?> GetMarketListingByIdAsync(Guid listingId, CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);
            return await db.DbContext.MarketListing
                .Where(l => l.ListingId == listingId)
                .SingleOrDefaultAsync(cancel);
        }

        public async Task UpsertMarketListingAsync(MarketListing listing)
        {
            await using var db = await GetDb();

            var existing = await db.DbContext.MarketListing
                .Where(l => l.ListingId == listing.ListingId)
                .SingleOrDefaultAsync();

            if (existing != null)
            {
                existing.Status = listing.Status;
                existing.SoldToCharacter = listing.SoldToCharacter;
                existing.SoldAt = listing.SoldAt;
                existing.SoldItemTag = listing.SoldItemTag;
            }
            else
            {
                db.DbContext.MarketListing.Add(listing);
            }

            await db.DbContext.SaveChangesAsync();
        }

        public async Task DeleteExpiredMarketListingsAsync(CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);

            var expired = await db.DbContext.MarketListing
                .Where(l => l.Status == "Active" && l.ExpiresAt < DateTime.UtcNow)
                .ToListAsync(cancel);

            foreach (var listing in expired)
                listing.Status = "Purged";

            if (expired.Count > 0)
                await db.DbContext.SaveChangesAsync(cancel);
        }

        public async Task AddMarketPricePointAsync(MarketPriceHistory point)
        {
            await using var db = await GetDb();
            db.DbContext.MarketPriceHistory.Add(point);
            await db.DbContext.SaveChangesAsync();
        }

        public async Task<List<MarketPriceHistory>> GetMarketPriceHistoryAsync(
            string prototypeId, int days = 30, CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);
            var since = DateTime.UtcNow.AddDays(-days);
            return await db.DbContext.MarketPriceHistory
                .Where(p => p.PrototypeId == prototypeId && p.Timestamp >= since)
                .OrderBy(p => p.Timestamp)
                .ToListAsync(cancel);
        }

        public async Task AddMarketSaleAsync(MarketSale sale)
        {
            await using var db = await GetDb();
            db.DbContext.MarketSale.Add(sale);
            await db.DbContext.SaveChangesAsync();
        }

        public async Task<List<MarketSale>> GetRecentMarketSalesAsync(int days = 14, CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);
            var since = DateTime.UtcNow.AddDays(-days);
            return await db.DbContext.MarketSale
                .Where(s => s.SoldAt >= since)
                .OrderByDescending(s => s.SoldAt)
                .ToListAsync(cancel);
        }

        public async Task<bool> IsItemMarketSoldAsync(string soldTag, CancellationToken cancel = default)
        {
            await using var db = await GetDb(cancel);
            return await db.DbContext.MarketSoldItem
                .AnyAsync(s => s.SoldTag == soldTag, cancel);
        }

        public async Task AddMarketSoldItemAsync(string soldTag)
        {
            await using var db = await GetDb();
            db.DbContext.MarketSoldItem.Add(new MarketSoldItem { SoldTag = soldTag });
            await db.DbContext.SaveChangesAsync();
        }

        #endregion

        protected void NotificationReceived(DatabaseNotification notification) =>
            OnNotificationReceived?.Invoke(notification);

        public virtual void Shutdown() { }
    }
}

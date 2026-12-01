// #Cythisiax Added - Checks every faction loadout kit yaml for mistakes that would otherwise just make an
// item quietly never show up. Wrong slot names, jobs that aren't in the kit, tiers no job can reach,
// missing playtime trackers, a job in two kits and so on. Each problem names the kit and the item, so
// whoever edited the yaml knows exactly what to fix.

using System.Collections.Generic;
using System.Linq;
using Content.Shared._Misfits.LoadoutKit;
using Content.Shared.Players.PlayTimeTracking;
using Content.Shared.Roles;
using Robust.Shared.Prototypes;

namespace Content.IntegrationTests.Tests._Misfits;

[TestFixture]
public sealed class LoadoutKitPrototypeTest
{
    [Test]
    public async Task LoadoutKitsAreValid()
    {
        await using var pair = await PoolManager.GetServerClient();
        var server = pair.Server;
        var protos = server.ResolveDependency<IPrototypeManager>();

        await server.WaitAssertion(() =>
        {
            var problems = new List<string>();
            var kits = protos.EnumeratePrototypes<LoadoutKitPrototype>().Where(k => !k.Abstract).ToList();

            var defaults = kits.Where(k => k.Default).Select(k => k.ID).ToList();
            if (defaults.Count != 1)
                problems.Add($"there should be exactly one kit with default: true, found {defaults.Count} ({string.Join(", ", defaults)})");

            // a job in two kits only ever gets the first one
            var owner = new Dictionary<string, string>();
            foreach (var kit in kits)
            {
                foreach (var job in kit.JobTiers.Keys)
                {
                    if (owner.TryGetValue(job, out var other))
                        problems.Add($"{kit.ID}: job {job} is also in kit {other}, a job can only be in one kit");
                    else
                        owner[job] = kit.ID;
                }
            }

            foreach (var kit in kits)
                CheckKit(kit, protos, problems);

            Assert.That(problems, Is.Empty, "Loadout kit problems:\n" + string.Join("\n", problems));
        });

        await pair.CleanReturnAsync();
    }

    private static void CheckKit(LoadoutKitPrototype kit, IPrototypeManager protos, List<string> problems)
    {
        var name = kit.ID;

        if (kit.Slots.Count == 0)
            problems.Add($"{name}: has no slots, give it parent: Default or a slots list");

        var slotIds = new HashSet<string>();
        foreach (var slot in kit.Slots)
        {
            if (!slotIds.Add(slot.Id))
                problems.Add($"{name}: slot {slot.Id} is listed twice");
            if (slot.Count < 1)
                problems.Add($"{name}: slot {slot.Id} has count {slot.Count}, it needs at least 1");
        }

        foreach (var weapon in new[] { LoadoutKitWeapon.Primary, LoadoutKitWeapon.Secondary })
        {
            var count = kit.Slots.Count(s => s.Weapon == weapon);
            if (count > 1)
                problems.Add($"{name}: {count} slots say weapon: {weapon}, only one can");
        }

        foreach (var job in kit.JobTiers.Keys)
        {
            if (!protos.HasIndex<JobPrototype>(job))
                problems.Add($"{name}: jobTiers has {job}, which isn't a job");
        }

        foreach (var pin in kit.PinTiers.Keys)
        {
            if (!protos.HasIndex<EntityPrototype>(pin))
                problems.Add($"{name}: pinTiers has {pin}, which isn't an entity");
        }

        // the highest level any job or pin in this kit can have, gear above it can never be picked
        var top = kit.JobTiers.Values.Concat(kit.PinTiers.Values).DefaultIfEmpty(0).Max();

        foreach (var section in kit.Sections)
        {
            var sectionName = section.Name ?? "unnamed section";
            foreach (var job in section.Jobs ?? new())
            {
                if (!kit.JobTiers.ContainsKey(job))
                    problems.Add($"{name}, {sectionName}: jobs has {job}, which isn't in this kit's jobTiers");
            }

            foreach (var entry in section.Entries)
            {
                var where = $"{name}, {sectionName}, {entry.Id}";

                if (!slotIds.Contains(entry.Slot))
                    problems.Add($"{where}: slot {entry.Slot} isn't one of this kit's slots ({string.Join(", ", slotIds)})");

                if (!protos.HasIndex<EntityPrototype>(entry.Id))
                    problems.Add($"{where}: isn't an entity");

                if (entry.Tier < 1)
                    problems.Add($"{where}: tier {entry.Tier}, tiers start at 1");
                else if (entry.Tier > top)
                    problems.Add($"{where}: tier {entry.Tier} but the highest job or pin in this kit is {top}, nobody can ever pick it");

                foreach (var job in entry.Jobs ?? new())
                {
                    if (!kit.JobTiers.ContainsKey(job))
                        problems.Add($"{where}: jobs has {job}, which isn't in this kit's jobTiers");
                    else if (section.Jobs is { Count: > 0 } sectionJobs && !sectionJobs.Contains(job))
                        problems.Add($"{where}: jobs has {job}, but the section is only for {string.Join(", ", sectionJobs)}");
                }

                if (entry.Hours > 0 && entry.Tracker == null)
                    problems.Add($"{where}: hours: {entry.Hours} needs a tracker: saying which role the hours are in");
                if (entry.Tracker is { } tracker)
                {
                    if (!protos.HasIndex<PlayTimeTrackerPrototype>(tracker))
                        problems.Add($"{where}: tracker {tracker} isn't a playtime tracker");
                    if (entry.Hours <= 0)
                        problems.Add($"{where}: has a tracker but no hours:");
                }
            }
        }
    }
}

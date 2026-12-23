using EveCommandCenter.Models;
using EveCommandCenter.Services;
using EveCommandCenter.Views;
using System.Windows;
using System.Windows.Controls;
using System.Reflection;

internal static partial class Program
{
    private static void CheckMiningHolds(string? render = null)
    {
        Check(!new MiningDashboardPreferences().ShowMiningCircles &&
            !System.Text.Json.JsonSerializer.Deserialize<MiningDashboardPreferences>("{}")!.ShowMiningCircles,
            "New and existing preferences default to classic L1/L2");
        Check(new MiningDashboardPreferences().ShowMiningHolds &&
            System.Text.Json.JsonSerializer.Deserialize<MiningDashboardPreferences>("{}")!.ShowMiningHolds &&
            !System.Text.Json.JsonSerializer.Deserialize<MiningDashboardPreferences>(
                System.Text.Json.JsonSerializer.Serialize(new MiningDashboardPreferences { ShowMiningHolds = false }))!.ShowMiningHolds,
            "Mining holds are on by default but can be hidden independently");
        Check(System.Text.Json.JsonSerializer.Deserialize<MiningDashboardPreferences>(System.Text.Json.JsonSerializer.Serialize(new MiningDashboardPreferences {ShowMiningCircles=true}))!.ShowMiningCircles,
            "Circle opt-in survives preference serialization");
        var now = new DateTime(2026, 10, 20, 12, 0, 0, DateTimeKind.Utc);
        var hull = new EveUniverseType { DogmaAttributes = new()
        {
            new() { AttributeId = 1556, Value = 31500 },
            new() { AttributeId = 3187, Value = 5 },
            new() { AttributeId = 3198, Value = 2.5 }
        }};
        Check(MiningHoldCapacity.For(hull, new[] {
            new EveSkillEntry {SkillId=17940, ActiveSkillLevel=5},
            new EveSkillEntry {SkillId=22551, ActiveSkillLevel=5}}) == 44296.875,
            "Mackinaw hold applies both ship-sourced skill bonuses");
        Check(MiningHoldCapacity.For(new(), Array.Empty<EveSkillEntry>()) == 0, "Missing capacity never defaults to a Hulk hold");
        Check(MiningHoldCapacity.IsExhumer(22544) && MiningHoldCapacity.IsExhumer(22546) && MiningHoldCapacity.IsExhumer(22548) &&
            !MiningHoldCapacity.IsExhumer(28606), "Live mining holds are scoped to the three exhumers");
        Check(MiningHoldCapacity.HasLiveMiningHold(28606), "Orca exposes a live mining hold as well as cached fleet storage");
        Check(MiningHoldCapacity.For(new EveUniverseType { DogmaAttributes = new() {
            new() { AttributeId=1556, Value=150000 }, new() { AttributeId=3212, Value=5 } } },
            new[] { new EveSkillEntry { SkillId=29637, ActiveSkillLevel=5 } }) == 187500,
            "Orca mining capacity includes Industrial Command Ships bonus from dogma");
        var priorIntel = new EveMiningShipIntel { CurrentShip = new() { ShipItemId=123 }, Defense = new(),
            MiningHoldInventory = new() { Complete=true, UsedM3=15000 } };
        var freshIntel = new EveMiningShipIntel { CurrentShip = new() { ShipItemId=123 },
            MiningHoldInventory = new() { Complete=true, UsedM3=500 } };
        var mergedIntel = BackgroundPilotRefresh.MergeSnapshot(priorIntel, freshIntel);
        Check(mergedIntel.MiningHoldInventory.UsedM3 == 500 && ReferenceEquals(mergedIntel.Defense, priorIntel.Defense),
            "A defence refresh failure cannot block newer mining inventory");
        var priorityIntel = new EveMiningShipIntel { CurrentShip = new() { ShipItemId=123 },
            MiningHoldInventory = new() { Complete=true, UsedM3=100, ObservedUtc=now.AddMinutes(1) } };
        var olderFit = new EveMiningShipIntel { CurrentShip = new() { ShipItemId=123 },
            MiningHoldInventory = new() { Complete=true, UsedM3=12000, ObservedUtc=now } };
        Check(BackgroundPilotRefresh.MergeSnapshot(priorityIntel, olderFit).MiningHoldInventory.UsedM3 == 100,
            "A slower fit refresh cannot overwrite newer priority hold data");
        var changedShip = new EveMiningShipIntel { CurrentShip = new() { ShipItemId=456 } };
        Check(!BackgroundPilotRefresh.MergeSnapshot(priorityIntel, changedShip).MiningHoldInventory.Complete,
            "Priority inventory is never carried into a different ship");
        Check(new EveMiningLaserView { CrystalClass="C" }.ShortCrystal == "C", "Type C crystal label is preserved");
        var laserDetector = typeof(EveSsoService).GetMethod("IsMiningLaserType", BindingFlags.NonPublic | BindingFlags.Static)!;
        Check((bool)laserDetector.Invoke(null, new object[] { new EveUniverseType { Name="Modulated Strip Miner II", GroupId=464 } })!,
            "Modulated strip miners are classified as mining lasers");
        using (var pricesJson = System.Text.Json.JsonDocument.Parse(
            "[{\"type_id\":101,\"average_price\":45.5,\"adjusted_price\":990}," +
            "{\"type_id\":102,\"adjusted_price\":100}," +
            "{\"type_id\":103,\"average_price\":0}]"))
        {
            var ccp = MiningMarketService.ParseInventoryAveragePrices(pricesJson.RootElement);
            Check(ccp.Count == 1 && ccp[101] == 45.5 && !ccp.ContainsKey(102),
                "Inventory valuation uses ESI average_price, never industry adjusted_price");
            var averageFleet = StatTrackerService.CalculateFleetMiningValue(
                new Dictionary<string, double> { ["Ore A"] = 100, ["Missing"] = 20 },
                ore => ore == "Ore A" ? ccp[101] : null);
            Check(averageFleet.Value == 4550 && averageFleet.MissingQuotes == 1,
                "Fleet TODAY uses CCP averages and flags missing official prices");
        }
        var tracker = new LiveMiningHold();
        tracker.Configure("A", 42, now);
        (double, double) Volumes(string _) => (10, .1);
        void Add(string kind, long units = 0, int seconds = 1) =>
            tracker.Record(new("A", now.AddSeconds(seconds), kind, "Ore", units), now.AddSeconds(seconds));
        Add("mined", 100);
        Check(tracker.Present("A", 10000, Volumes).Percent == 10, "Live mining adds physical volume");
        Check(tracker.Present("A", 10000, Volumes).EvidenceTag == "LOG?", "Unanchored session estimate is visible");
        Add("compress", 100);
        Check(Math.Abs(tracker.Present("A", 10000, Volumes).Percent - .1) < .0001, "Compression replaces raw volume with compressed volume");
        Add("full", seconds: 2);
        Check(tracker.Present("A", 10000, Volumes).Percent == 100, "Full notification anchors to actual ship capacity");
        Check(tracker.Present("A", 10000, Volumes).EvidenceTag == "LOG", "Full anchor raises evidence confidence without claiming live inventory");
        Add("compress", 100, seconds: 3);
        Check(Math.Abs(tracker.Present("A", 10000, Volumes).Percent - 90.1) < .0001, "Compression reduces an anchored full hold");
        // Regression: a miner hits 100%, compresses in space, and restarts its
        // lasers. It must not require the user to hit Reset after each cycle.
        var recover = new LiveMiningHold();
        var anchor = DateTime.UtcNow.AddSeconds(-20);
        recover.Configure("Sikran", 42, anchor);
        recover.Record(new("Sikran", anchor.AddSeconds(1), "full"), anchor.AddSeconds(1));
        Check(recover.Present("Sikran", 10000, Volumes).Percent == 100,
            "A real full-hold notification anchors the miner at capacity");
        var compressed = LiveMiningHold.Parse(
            $"[ {anchor.AddSeconds(3):yyyy.MM.dd HH:mm:ss} ] (notify) Successfully compressed 100 Ore into 100 Compressed Ore.", "Sikran");
        Check(compressed is { Kind: "compress", Units: 100, Ore: "Ore" },
            "Compression with a source quantity is accepted as the pilot's own event");
        recover.Record(compressed!, anchor.AddSeconds(3));
        Check(Math.Abs(recover.Present("Sikran", 10000, Volumes).Percent - 90.1) < .0001,
            "Successful compression unpins a full mining hold without a Reset click");
        recover.Record(new("Sikran", anchor.AddSeconds(5), "mined", "Ore", 50), anchor.AddSeconds(5));
        Check(Math.Abs(recover.Present("Sikran", 10000, Volumes).Percent - 95.1) < .0001,
            "New laser pulls accumulate automatically after a full/compression cycle");
        recover.Record(new("Sikran", anchor.AddSeconds(1), "full"), anchor.AddSeconds(6));
        Check(Math.Abs(recover.Present("Sikran", 10000, Volumes).Percent - 95.1) < .0001,
            "Delayed duplicate full warnings do not overwrite later compression and mining");
        recover.Record(compressed!, anchor.AddSeconds(7));
        Check(Math.Abs(recover.Present("Sikran", 10000, Volumes).Percent - 95.1) < .0001,
            "Replayed compression notifications do not subtract cargo twice");
        recover.Record(new("Sikran", anchor.AddSeconds(8), "full"), anchor.AddSeconds(8));
        Check(recover.Present("Sikran", 10000, Volumes).Percent == 100,
            "A genuinely new full-hold notification can anchor the next cycle");
        Check(LiveMiningHold.Parse(
            $"[ {anchor.AddSeconds(9):yyyy.MM.dd HH:mm:ss} ] (notify) Other Miner compressed 100 Ore using your compression services.", "Sikran") == null,
            "Another pilot's compression service remains excluded");
        // A whole-second timestamp cannot distinguish the two notifications.
        // Test both delivery orders, duplicate warnings, subsequent mining and
        // a genuinely later full warning using the actual Hulk capacity.
        foreach (bool compressionFirst in new[] { false, true })
        {
            var race = new LiveMiningHold();
            race.Configure("Mundifari", 42, now);
            race.Configure("Other", 43, now);
            var raceStamp = now.AddSeconds(10);
            var full = new HoldLogEvent("Mundifari", raceStamp, "full");
            var compress = new HoldLogEvent("Mundifari", raceStamp, "compress", "Zeolites", 500);
            race.Record(compressionFirst ? compress : full, raceStamp);
            race.Record(compressionFirst ? full : compress, raceStamp);
            race.Record(full, raceStamp.AddSeconds(1));
            race.Record(compress, raceStamp.AddSeconds(1));
            Check(Math.Abs(race.Present("Mundifari", 11500, Volumes).Percent - 6550d / 11500 * 100) < .0001,
                "Same-second full and compression notifications recover in either order without replaying duplicate compression");
            race.Record(new("Mundifari", raceStamp.AddSeconds(2), "mined", "Zeolites", 100), raceStamp.AddSeconds(2));
            Check(Math.Abs(race.Present("Mundifari", 11500, Volumes).Percent - 7550d / 11500 * 100) < .0001,
                "Mining resumes after the same-second race");
            Check(race.Present("Other", 11500, Volumes).Percent == 0,
                "Compression recovery is isolated to the affected pilot");
            race.Record(new("Mundifari", raceStamp.AddSeconds(3), "full"), raceStamp.AddSeconds(3));
            Check(race.Present("Mundifari", 11500, Volumes).Percent == 100,
                "A later genuine full warning still anchors the next cycle");
        }
        // Reduced replay of the actual 17 December Mundifari log. Only the
        // physical-volume resolver is synthetic; messages and quantities are real.
        var observed = new LiveMiningHold();
        var observedStart = new DateTime(2026, 12, 17, 13, 4, 0, DateTimeKind.Utc);
        observed.Configure("Mundifari", 42, observedStart);
        foreach (var line in new[] {
            "[ 2026.12.17 13:04:17 ] (notify) Successfully compressed Zeolites into 536 Compressed Zeolites.",
            "[ 2026.12.17 13:04:17 ] (notify) Successfully compressed Brimful Zeolites into 199 Compressed Brimful Zeolites.",
            "[ 2026.12.17 13:04:17 ] (notify) Your Abyssal Modulated Strip Miner has completed operations. Ship's cargo hold is full."
        })
        {
            var evt = LiveMiningHold.Parse(line, "Mundifari")!;
            Check(evt != null, "Observed December mining hold notification parses");
            observed.Record(evt!, evt!.Utc);
        }
        Check(Math.Abs(observed.Present("Mundifari", 11500, Volumes).Percent - (11500 - 735 * 9.9) / 11500 * 100) < .0001,
            "Observed same-second mixed-ore compression is not erased by the full warning");
        var morning = new LiveMiningHold();
        morning.Configure("Mundifari", 42, new DateTime(2026, 12, 17, 10, 12, 0, DateTimeKind.Utc));
        foreach (var line in new[] {
            "[ 2026.12.17 10:12:24 ] (notify) Your Abyssal Modulated Strip Miner has completed operations. Ship's cargo hold is full.",
            "[ 2026.12.17 10:12:25 ] (notify) Successfully compressed Zeolites into 709 Compressed Zeolites.",
            "[ 2026.12.17 10:12:26 ] (notify) Your Abyssal Modulated Strip Miner has completed operations. Ship's cargo hold is full."
        })
        {
            var evt = LiveMiningHold.Parse(line, "Mundifari")!;
            morning.Record(evt, evt.Utc);
        }
        Check(Math.Abs(morning.Present("Mundifari", 11500, Volumes).Percent - (11500 - 709 * 9.9) / 11500 * 100) < .0001,
            "Observed delayed second warning does not discard confirmed compression");
        var morningResume = new DateTime(2026, 12, 17, 10, 12, 27, DateTimeKind.Utc);
        morning.Record(new("Mundifari", morningResume, "mined", "Zeolites", 709), morningResume);
        morning.Record(new("Mundifari", morningResume.AddSeconds(1), "full"), morningResume.AddSeconds(1));
        Check(morning.Present("Mundifari", 11500, Volumes).Percent == 100,
            "Fresh mining followed by a full warning can anchor even inside the duplicate window");
        // A late mining line must not be replayed after a later compression.
        var reorder = new LiveMiningHold();
        reorder.Configure("A", 42, now);
        reorder.Record(new("A", now.AddSeconds(3), "compress", "Ore", 100), now.AddSeconds(3));
        reorder.Record(new("A", now.AddSeconds(2), "mined", "Ore", 100), now.AddSeconds(4));
        Check(Math.Abs(reorder.Present("A", 10000, Volumes).Percent - .1) < .0001,
            "Distinct timestamps replay chronologically even if delivered out of order");
        tracker.Empty("A", now.AddSeconds(4));
        Check(tracker.Present("A", 10000, Volumes).Percent == 0, "Explicit empty correction resets accumulated contents");
        Add("mined", 100);
        Check(tracker.Present("A", 10000, Volumes).Percent == 0, "Old events cannot resurrect unloaded ore");
        tracker.Configure("A", 43, now);
        Add("mined", 100);
        Check(tracker.Present("A", 10000, _ => (0, 0)).VolumeText == "Waiting for volumes", "Missing volumes remain unknown rather than showing a false empty hold");
        Check(tracker.Present("A", 0, Volumes).VolumeText == "Capacity unavailable", "Missing capacity is explicit");
        tracker.Configure("A", 44, now);
        Check(tracker.Present("A", 10000, Volumes).Percent == 0, "Changing ship resets its estimate");
        tracker.Record(new("A", now.AddSeconds(1), "mined", "Ore", 100), now.AddMinutes(10));
        Check(tracker.Present("A", 10000, Volumes).Percent == 0, "Replayed stale log lines do not fill the current ship");
        Check(LiveMiningHold.Parse("[ 2026.10.20 12:00:00 ] (notify) Successfully compressed Brimful Sylvite into 1,234 Compressed Brimful Sylvite.", "A") is { Kind: "compress", Units: 1234, Ore: "Brimful Sylvite" },
            "Real compression log format preserves resource and units");
        Check(LiveMiningHold.Parse("[ 2026.10.20 12:00:00 ] (notify) Other Pilot compressed 123 Ore using your compression services.", "A") == null,
            "Other pilots using an Orca compressor do not change its own hold");
        Check(LiveMiningHold.Parse("[ 2026.10.20 12:00:00 ] (notify) Ship's cargo hold is full.", "A")?.Kind == "full",
            "Full-hold notification format is recognised");
        Check(LiveMiningHold.Parse("[ 2026.10.20 12:00:00 ] (chat) Ship's cargo hold is full.", "A") == null, "Chat text cannot anchor inventory");
        var pulls = new List<MiningStatusRings.Pull>();
        for (int n = 0; n < 6; n++)
        {
            pulls.Add(new(now.AddSeconds(n * 12), 80, "Ore", false));
            pulls.Add(new(now.AddSeconds(n * 12 + 2), 90, "Ore", false));
        }
        var healthy = MiningStatusRings.Build(2, false, false, pulls, now.AddSeconds(64));
        Check(healthy.All(r => r.Accent == "#65D5B6"), "Independent regular streams learn separate green rings");
        pulls.Add(new(now.AddSeconds(72), 80, "Ore", false));
        pulls.Add(new(now.AddSeconds(84), 80, "Ore", false));
        var stopped = MiningStatusRings.Build(2, false, false, pulls, now.AddSeconds(85));
        Check(stopped[0].Accent == "#65D5B6" && stopped[1].Accent == "#E88991", "Only the stopped stream turns red");
        Check(stopped[0].StatusSymbol=="\u25B6" && stopped[1].StatusSymbol=="\u25A0" && stopped[1].ClassicText=="L2" && stopped[1].PulseStopped,
            "Classic labels show play for running and pulsing stop without a stale cycle duration");
        pulls.Add(new(now.AddSeconds(86), 90, "Ore", false));
        Check(MiningStatusRings.Build(2, false, false, pulls, now.AddSeconds(87)).All(r => r.Accent == "#65D5B6"),
            "Resuming stream recovers its own ring");
        Check(MiningStatusRings.Build(2, false, true, pulls, now.AddSeconds(120)).All(r => r.Accent == "#829C9F"), "Muted rings do not show alarm red");
        Check(MiningStatusRings.Build(2, true, false, pulls, now).Count == 0 &&
            MiningStatusRings.Build(-1, false, false, pulls, now).Count == 0, "Orca drones and unknown fits do not invent laser rings");
        Check(MiningStatusRings.Build(1, false, false, Array.Empty<MiningStatusRings.Pull>(), now).Single().Timing == "Learning", "Single-laser learning never invents a second ring");
        var critical = pulls.Take(12).Append(new MiningStatusRings.Pull(now.AddSeconds(72), 800, "Ore", true));
        Check(MiningStatusRings.Build(2, false, false, critical, now.AddSeconds(73))[0].Accent == "#65D5B6", "Critical pull advances a uniquely matching stream without changing its yield baseline");
        var identical = Enumerable.Range(0, 6).SelectMany(n => new[] {
            new MiningStatusRings.Pull(now.AddSeconds(n * 12), 80, "Ore", false),
            new MiningStatusRings.Pull(now.AddSeconds(n * 12), 80, "Ore", false)});
        Check(MiningStatusRings.Build(2, false, false, identical, now.AddSeconds(65)).All(r => r.CycleText == "12s"),
            "Coincident identical pulls learn their common cycle without inventing physical slot identity");
        Check(MiningStatusRings.Build(2, false, false, pulls, now.AddMinutes(20)).All(r => r.IsStopped && r.PulseStopped),
            "Both stopped streams retain their learned stop indicators during a long idle session");
        var mixedOre = Enumerable.Range(0, 8).SelectMany(n => new[] {
            new MiningStatusRings.Pull(now.AddSeconds(n * 24), n == 5 ? 53 : 54, "Bitumens", false),
            new MiningStatusRings.Pull(now.AddSeconds(n * 24), 162, "Bitumens", true),
            new MiningStatusRings.Pull(now.AddSeconds(n * 24 + 1), 54, "Brimful Bitumens", false),
            new MiningStatusRings.Pull(now.AddSeconds(n * 24 + 1), 162, "Brimful Bitumens", true) }).ToArray();
        var mixedRows = MiningStatusRings.Build(2, false, false, mixedOre, now.AddSeconds(170));
        Check(mixedRows.All(r => r.CycleText == "24s" && r.Accent == "#65D5B6") && mixedRows.Select(r => r.OreText).Distinct().Count() == 2,
            "ORE strip miners learn alternating ore streams despite supplemental critical yields and unit rounding");
        var oneContinues = mixedOre.Append(new MiningStatusRings.Pull(now.AddSeconds(192), 54, "Brimful Bitumens", false))
            .Append(new MiningStatusRings.Pull(now.AddSeconds(216), 54, "Brimful Bitumens", false));
        var unrelatedPull = mixedOre.Append(new MiningStatusRings.Pull(now.AddSeconds(170), 999, "Unmatched ore", true));
        Check(MiningStatusRings.Build(2, false, false, unrelatedPull, now.AddSeconds(171))
            .All(r => r.Accent == "#65D5B6"), "Unmatched critical observation does not blank both healthy lanes");
        var boostChange = Enumerable.Range(0, 8).SelectMany(n => new[] {
            new MiningStatusRings.Pull(now.AddSeconds(n*24), 50, "Ore A", false),
            new MiningStatusRings.Pull(now.AddSeconds(n*24+8), 50, "Ore B", false) })
            .Concat(Enumerable.Range(0, 8).SelectMany(n => new[] {
                new MiningStatusRings.Pull(now.AddSeconds(192+n*18), 75, "Ore A", false),
                new MiningStatusRings.Pull(now.AddSeconds(200+n*18), 75, "Ore B", false) }));
        Check(MiningStatusRings.Build(2,false,false,boostChange,now.AddSeconds(327))
            .All(r => r.Accent == "#65D5B6" && r.CycleText == "18s"),
            "Both lanes recover after a boost changes yield and cadence during continuous mining");
        var lowerBoost = Enumerable.Range(0, 8).SelectMany(n => new[] {
            new MiningStatusRings.Pull(now.AddSeconds(n*24), 100, "Ore A", false),
            new MiningStatusRings.Pull(now.AddSeconds(n*24+8), 100, "Ore B", false) })
            .Concat(Enumerable.Range(0, 8).SelectMany(n => new[] {
                new MiningStatusRings.Pull(now.AddSeconds(192+n*30), 50, "Ore A", false),
                new MiningStatusRings.Pull(now.AddSeconds(200+n*30), 50, "Ore B", false) }));
        Check(MiningStatusRings.Build(2,false,false,lowerBoost,now.AddSeconds(411))
            .All(r => r.Accent == "#65D5B6" && r.CycleText == "30s"),
            "Repeated lower yields after losing boost recover instead of being ignored as partial holds");
        var mixedStopped = MiningStatusRings.Build(2, false, false, oneContinues, now.AddSeconds(217));
        Check(mixedStopped.Count(r => r.Accent == "#E88991") == 1 && mixedStopped.Count(r => r.Accent == "#65D5B6") == 1,
            "Only the stopped ore stream turns red while the other resource continues");
        var bothStopped=MiningStatusRings.Build(2,false,false,identical,now.AddSeconds(100));
        Check(bothStopped.Count(r=>r.IsStopped && r.PulseStopped && r.CentreText=="")==2,
            "Simultaneous mining stops show two independent pulsing stop symbols");
        var restarted=identical.Concat(new[] {new MiningStatusRings.Pull(now.AddSeconds(120),80,"Ore",false),new MiningStatusRings.Pull(now.AddSeconds(120),80,"Ore",false)});
        Check(MiningStatusRings.Build(2,false,false,restarted,now.AddSeconds(121)).All(r=>!r.IsStopped && r.Accent=="#65D5B6"),
            "Both stopped miners recover after simultaneous new pulls");
        var fullRestart = Enumerable.Range(0, 12).SelectMany(n => new[] {
            new MiningStatusRings.Pull(now.AddSeconds(n*24),54,"Bitumens",false),
            new MiningStatusRings.Pull(now.AddSeconds(n*24+10),54,"Bitumens",false)}).ToList();
        fullRestart.Add(new(now.AddSeconds(288),4,"Bitumens",false));
        foreach (int second in new[] {298,319,322,343,346,368,370,392,394,416,418})
            fullRestart.Add(new(now.AddSeconds(second),54,"Bitumens",false));
        Check(MiningStatusRings.Build(2,false,false,fullRestart,now.AddSeconds(323)).All(r=>r.Accent=="#65D5B6"),
            "Full hold partial pull and changed restart phase recover both mining streams");
        // After an extended 100%-hold stoppage, a new full-size observed yield
        // must relearn rather than preserve dead track identities indefinitely.
        var beforeFull = Enumerable.Range(0, 12).SelectMany(n => new[] {
            new MiningStatusRings.Pull(now.AddSeconds(n * 24), 50, "Ore", false),
            new MiningStatusRings.Pull(now.AddSeconds(n * 24 + 10), 50, "Ore", false)
        });
        var afterFull = Enumerable.Range(0, 6).SelectMany(n => new[] {
            new MiningStatusRings.Pull(now.AddSeconds(420 + n * 24), 85, "Ore", false),
            new MiningStatusRings.Pull(now.AddSeconds(430 + n * 24), 85, "Ore", false)
        });
        var restartRows = MiningStatusRings.Build(2, false, false,
            beforeFull.Concat(afterFull), now.AddSeconds(551));
        Check(restartRows.Count == 2 && restartRows.All(r =>
            r.Accent == "#65D5B6" && r.CycleText == "24s"),
            "Both laser streams relearn changed yield after a full-hold pause without Reset");
        var singleRunning=Enumerable.Range(0,16).Select(n=>new MiningStatusRings.Pull(now.AddSeconds(n*24),54,"Bitumens",false));
        var singleRows=MiningStatusRings.Build(2,false,false,singleRunning,now.AddSeconds(361));
        Check(singleRows.Count(r=>r.Accent=="#65D5B6")==1 && singleRows.Count(r=>r.Timing=="Learning")==1,
            "Two fitted modules alone do not invent a second active stream");
        foreach (int stagger in new[] {8, 11, 13, 16})
        {
            var phased = Enumerable.Range(0, 16).SelectMany(n=>new[] {
                new MiningStatusRings.Pull(now.AddSeconds(n*24),54,"Bitumens",false),
                new MiningStatusRings.Pull(now.AddSeconds(n*24+stagger),54,"Bitumens",false) }).ToArray();
            var rows = MiningStatusRings.Build(2,false,false,phased,now.AddSeconds(16*24-1));
            Check(rows.All(r=>r.CycleText=="24s" && r.Accent=="#65D5B6"),
                $"Staggered identical miners ({stagger}s offset) both retain their full cycle");
            var continuing = phased.Concat(Enumerable.Range(16,4).Select(n=>new MiningStatusRings.Pull(now.AddSeconds(n*24),54,"Bitumens",false)));
            rows=MiningStatusRings.Build(2,false,false,continuing,now.AddSeconds(19*24+1));
            Check(rows.Count(r=>r.Accent=="#E88991")==1 && rows.Count(r=>r.Accent=="#65D5B6")==1,
                $"Staggered miners ({stagger}s offset) keep the stopped stream separate");
        }
        int[] replay0 = new[] {0,13,24,37,48,62,72,86,96,110,120,134,144,159,170,183,194,207,218,231,242,255,266,279,290,303,315,327,339,351,363,375,387,400,411,424,436,448,460};
        int[] replay1 = new[] {0,8,24,33,48,57,72,81,96,105,120,129,145,154,170,178,194,202,218,226,242,250,266,274,290,298,315,323,339,347,363,371,387,396,412,420,436,444,460,469};
        foreach(var offsets in new[] {replay0,replay1})
        {
            var replay=offsets.Select(t=>new MiningStatusRings.Pull(now.AddSeconds(t),54,"Bitumens",false)).ToArray();
            bool stable=true;
            for(int second=120;second<=offsets[^1];second++)
            {
                var rows=MiningStatusRings.Build(2,false,false,replay,now.AddSeconds(second));
                stable &= rows.All(r=>r.Accent=="#65D5B6" && double.TryParse(r.CycleText.TrimEnd('s'), out var cycle) && cycle>=23 && cycle<=25);
            }
            Check(stable,"Recorded staggered mining cadence remains green and visible at every replayed second");
        }
        Check(mixedStopped.Count(r=>r.IsStopped && r.PulseStopped && r.CentreText=="")==1 && mixedStopped.Count(r=>!r.IsStopped && r.CentreText==r.CycleText && r.CentreText!="--")==1,
            "Stopped stream replaces its cycle label with a stop indicator while the running stream retains its time");
        Check(MiningStatusRings.Build(2,false,true,oneContinues,now.AddSeconds(217)).All(r=>!r.PulseStopped),
            "Muted mining streams do not flash a red alert");
        var ship = new EveCurrentShipView {ShipItemId=100, ShipTypeId=28606};
        var assets = new List<EveAssetItem> {
            new() {ItemId=100, TypeId=28606},
            new() {ItemId=200, TypeId=1, LocationId=100, LocationFlag="FleetHangar", Quantity=3, IsSingleton=false},
            new() {ItemId=201, TypeId=1, LocationId=100, LocationFlag="FleetHangar", Quantity=1, IsSingleton=true},
            new() {ItemId=202, TypeId=1, LocationId=200, LocationFlag="Unlocked", Quantity=100},
            new() {ItemId=203, TypeId=1, LocationId=100, LocationFlag="Cargo", Quantity=100}
        };
        Task<EveUniverseType> Type(int id) => Task.FromResult(id == 28606
            ? new EveUniverseType {DogmaAttributes=new() {new() {AttributeId=912,Value=40000}}}
            : new EveUniverseType {Volume=10,PackagedVolume=2});
        var fleet = MiningHoldSnapshots.ReadAsync(ship, assets, now, Type).GetAwaiter().GetResult();
        Check(fleet.Complete && fleet.UsedM3 == 16 && fleet.BaseCapacityM3 == 40000,
            "Fleet snapshot uses direct hold contents and packaged/singleton volume without nested double counting");
        assets.Add(new() {ItemId=204,TypeId=1,LocationId=100,LocationFlag="SpecializedOreHold",Quantity=500,IsSingleton=false});
        Task<EveUniverseType> MiningType(int id) => id==28606 ? Task.FromResult(new EveUniverseType {DogmaAttributes=new() {new() {AttributeId=1556,Value=150000}}}) : Type(id);
        var miningInventory=MiningHoldSnapshots.ReadAsync(ship,assets,now,MiningType,"SpecializedOreHold",1556).GetAwaiter().GetResult();
        Check(miningInventory.Complete && miningInventory.UsedM3==1000 && miningInventory.BaseCapacityM3==150000,
            "Orca mining inventory includes compressed cargo already aboard and excludes fleet/cargo holds");
        assets.RemoveAll(a=>a.LocationFlag=="SpecializedOreHold");
        var emptiedInventory=MiningHoldSnapshots.ReadAsync(ship,assets,now.AddMinutes(5),MiningType,"SpecializedOreHold",1556).GetAwaiter().GetResult();
        Check(emptiedInventory.Complete && emptiedInventory.UsedM3==0 && MiningHoldSnapshots.Present("Mining",emptiedInventory,now.AddMinutes(5),true).Percent==0,
            "Refreshed empty mining inventory clears the previous cargo amount without manual reset");
        assets.RemoveAt(0);
        Check(!MiningHoldSnapshots.ReadAsync(ship, assets, now, Type).GetAwaiter().GetResult().Complete,
            "Ship absent from snapshot cannot be declared an empty fleet hangar");
        var unknown = MiningHoldSnapshots.Present("Fleet", new(), now);
        Check(unknown.VolumeText == "Unavailable" && unknown.EvidenceTag == "?", "Unobserved Orca fleet hold is not reported empty");
        var stale = MiningHoldSnapshots.Present("Fleet", new() {Complete=true, UsedM3=100, BaseCapacityM3=40000, ObservedUtc=now.AddHours(-1)}, now);
        Check(stale.VolumeText.StartsWith("Old:") && stale.Accent == "#829C9F" && stale.EvidenceTag == "OLD", "Stale fleet inventory remains visibly stale");
        if (render == null) return;

        var window = CheckCharacterOverview();
        var flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var prefs = (MiningDashboardPreferences)typeof(MiningFleetOverviewWindow).GetField("_prefs", flags)!.GetValue(window)!;
        prefs.CharacterOverviewMiningMode = true;
        prefs.FleetOverviewAutoFit = false;
        // The default is visible; leave it enabled for the render tests.
        prefs.ShowMiningHolds = true;
        var intel = (Dictionary<string, EveMiningShipIntel>)typeof(MiningFleetOverviewWindow).GetField("_pilotIntel", flags)!.GetValue(window)!;
        intel["Pilot A"] = new() {CurrentShip=new() {TypeName="Orca",ShipTypeId=28606,ShipItemId=1},MiningLaserCount=0,MiningHoldCapacityM3=187500};
        intel["Pilot B"] = new() {CurrentShip=new() {TypeName="Mackinaw",ShipTypeId=22548,ShipItemId=2},MiningLaserCount=0,MiningHoldCapacityM3=44296.875};
        typeof(MiningFleetOverviewWindow).GetMethod("RefreshCards", flags)!.Invoke(window, null);
        var items = (ItemsControl)window.FindName("MinerItems");
        var pendingCard = items.Items.Cast<object>().Single(c => (string)c.GetType().GetProperty("Character")!.GetValue(c)! == "Pilot B");
        Check(((IReadOnlyList<MiningStatusRings.Row>)pendingCard.GetType().GetProperty("StatusRings")!.GetValue(pendingCard)!).Count==2,
            "A zero-laser cached fit on an exhumer keeps log-learning rings visible");
        Check((Visibility)pendingCard.GetType().GetProperty("RingsVisibility")!.GetValue(pendingCard)! ==Visibility.Collapsed &&
            (Visibility)pendingCard.GetType().GetProperty("CompactClassicVisibility")!.GetValue(pendingCard)! ==Visibility.Visible,
            "Classic text is displayed by default while circles are hidden");
        prefs.ShowMiningCircles=true;
        typeof(MiningFleetOverviewWindow).GetMethod("RefreshCards", flags)!.Invoke(window, null);
        var enabledCard=items.Items.Cast<object>().Single(c=>(string)c.GetType().GetProperty("Character")!.GetValue(c)! =="Pilot B");
        Check((Visibility)enabledCard.GetType().GetProperty("RingsVisibility")!.GetValue(enabledCard)! ==Visibility.Visible,
            "Enabling circles switches the rendered card presentation");
        prefs.ShowMiningCircles=false;
        typeof(MiningFleetOverviewWindow).GetMethod("RefreshCards", flags)!.Invoke(window, null);
        foreach (var classicCard in items.Items)
        {
            var classicType=classicCard.GetType();
            classicType.GetProperty("StatusRings")!.SetValue(classicCard, stopped.Select(r => r with { CrystalText="ORE" }).ToArray());
            classicType.GetProperty("LaserPrimaryText")!.SetValue(classicCard,"L1 24.0s ");
            classicType.GetProperty("LaserPrimaryCrystal")!.SetValue(classicCard,"B");
            classicType.GetProperty("LaserSecondaryText")!.SetValue(classicCard,"   L2 24.5s ");
            classicType.GetProperty("LaserSecondaryCrystal")!.SetValue(classicCard,"B");
        }
        items.Items.Refresh();
        window.Width=800;
        Render(window, render + ".classic.png");
        var classicLabels=Walk(items).OfType<TextBlock>().Where(t=>t.DataContext is MiningStatusRings.Row r && t.Text==r.ClassicText && t.ActualHeight>0).ToArray();
        var classicHolds=Walk(items).OfType<Border>().Where(b=>b.DataContext is MiningHoldSnapshots.Row r && r.Label=="Mining" && b.CornerRadius.TopLeft==4).ToArray();
        Check(classicLabels.Length==2 && classicHolds.Length==2 && classicHolds[1].TranslatePoint(new Point(),items).Y - (classicLabels[0].TranslatePoint(new Point(),items).Y+classicLabels[0].ActualHeight)<20,
            "Classic L1/L2 and mining hold stay flush even with an Orca fleet hangar in another card");
        Check(Walk(items).OfType<System.Windows.Shapes.Path>().Count(p=>p.DataContext is MiningStatusRings.Row && p.Width==7 && p.ActualHeight>0)==2,
            "Classic play/stop icons use small vector shapes without circular animations");
        foreach (var card in items.Items)
        {
            var type = card.GetType();
            type.GetProperty("DetailedMiningVisibility")!.SetValue(card, Visibility.Visible);
            type.GetProperty("PreviewVisibility")!.SetValue(card, Visibility.Collapsed);
            type.GetProperty("MiningVisibility")!.SetValue(card, Visibility.Visible);
            type.GetProperty("CombatVisibility")!.SetValue(card, Visibility.Collapsed);
            type.GetProperty("StatusRings")!.SetValue(card, stopped.Select(r => r with { CrystalText = "ORE", OreText = "Brimful Bitumens" }).ToArray());
            type.GetProperty("RingsVisibility")!.SetValue(card, Visibility.Visible);
            type.GetProperty("CompactClassicVisibility")!.SetValue(card, Visibility.Collapsed);
            type.GetProperty("LaserFallbackVisibility")!.SetValue(card, Visibility.Collapsed);
            type.GetProperty("HoldRows")!.SetValue(card, new[] {new MiningHoldSnapshots.Row("Mining","~9,250 / 11,500 m\u00b3",80.4,"#E0BA68","Live estimate", "Pilot B")});
        }
        var orcaCard = items.Items[0]; var orcaType = orcaCard.GetType();
        orcaType.GetProperty("StatusRings")!.SetValue(orcaCard, Array.Empty<MiningStatusRings.Row>());
        orcaType.GetProperty("RingsVisibility")!.SetValue(orcaCard, Visibility.Collapsed);
        orcaType.GetProperty("LaserFallbackVisibility")!.SetValue(orcaCard, Visibility.Visible);
        orcaType.GetProperty("LaserText")!.SetValue(orcaCard, "DRONE MINING");
        orcaType.GetProperty("HoldVisibility")!.SetValue(orcaCard, Visibility.Visible);
        // The production overview deliberately displays ONLY Orca mining cargo.
        // Do not re-introduce the removed Fleet Hangar in the visual test fixture.
        orcaType.GetProperty("HoldRows")!.SetValue(orcaCard, new[] {
            new MiningHoldSnapshots.Row("Mining", "~12,500 / 187,500 m\u00b3", 6.67, "#65D5B6", "Live estimate", "Pilot A") });
        items.Items.Refresh();
        window.Width = 800;
        Render(window, render);
        IEnumerable<DependencyObject> Walk(DependencyObject parent)
        {
            for (int i=0; i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child=System.Windows.Media.VisualTreeHelper.GetChild(parent,i); yield return child;
                foreach(var nested in Walk(child)) yield return nested;
            }
        }
        var frames=Walk(items).OfType<Border>().Where(b=>b.CornerRadius.TopLeft==7 && b.ActualWidth>150).ToArray();
        Check(frames.Length>=2 && !Grid.GetIsSharedSizeScope(items) &&
              Walk(items).OfType<Grid>().Where(g=>g.RowDefinitions.Count==9).All(g=>
                  g.RowDefinitions.Cast<RowDefinition>().All(row=>string.IsNullOrEmpty(row.SharedSizeGroup))),
            "Orca and exhumer cards measure independently instead of reserving the largest hold row");
        var pills=Walk(items).OfType<Border>().Where(b=>b.CornerRadius.TopLeft==8 && b.DataContext is MiningStatusRings.Row).ToArray();
        Check(pills.Length==2 && Math.Abs(pills[0].TranslatePoint(new Point(), items).Y-pills[1].TranslatePoint(new Point(), items).Y)<1,
            "Both mining rings fit side by side at normal card width");
        var miningBars=Walk(items).OfType<Border>().Where(b=>b.CornerRadius.TopLeft==4 && b.DataContext is MiningHoldSnapshots.Row r && r.Label=="Mining").ToArray();
        Check(miningBars.Length==2 && pills.Length==2 && miningBars[1].TranslatePoint(new Point(), items).Y-(pills[0].TranslatePoint(new Point(), items).Y+pills[0].ActualHeight)<24,
            "Mining hold sits directly below the rings without a reserved second-hold gap");
        Check(!Walk(items).OfType<Border>().Any(b=>b.DataContext is MiningHoldSnapshots.Row r && r.Label=="Fleet"),
            "Orca Fleet Hangar is not rendered; only Mining cargo remains");
        var resets = Walk(items).OfType<Button>().Where(b=>Equals(b.Content,"Reset") && b.Visibility==Visibility.Visible).ToArray();
        Check(resets.Length==2 && resets.All(b=>b.DataContext is MiningHoldSnapshots.Row { Label: "Mining" }),
            "Each mining bar has a small Reset button; cached fleet inventory has none");
        var liveTracker = (StatTrackerService)typeof(MiningFleetOverviewWindow).GetField("_tracker", flags)!.GetValue(window)!;
        var stamp = DateTime.UtcNow;
        liveTracker.MiningHold.Configure("Pilot A",1,stamp.AddSeconds(-2));
        liveTracker.MiningHold.Configure("Pilot B",2,stamp.AddSeconds(-2));
        liveTracker.MiningHold.Record(new("Pilot A",stamp,"mined","Ore",100),stamp);
        liveTracker.MiningHold.Record(new("Pilot B",stamp,"mined","Ore",100),stamp);
        var resetA = resets.Single(b=>((MiningHoldSnapshots.Row)b.DataContext).ResetPilot=="Pilot A");
        resetA.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Check(liveTracker.MiningHold.Present("Pilot A",10000,Volumes).Percent==0 && liveTracker.MiningHold.Present("Pilot B",10000,Volumes).Percent==10,
            "Reset button clears only its pilot's estimate");
        // Use existing ESI ore-inventory data for Orcas, never calling it live.
        intel["Pilot A"].MiningHoldInventory = new EveShipHoldSnapshot {
            UsedM3 = 51250, BaseCapacityM3 = 150000, Complete = true,
            ObservedUtc = DateTimeOffset.UtcNow, Detail = "Test snapshot"
        };
        typeof(MiningFleetOverviewWindow).GetMethod("RefreshCards", flags)!.Invoke(window, null);
        var orcaCardEsi=items.Items.Cast<object>().Single(c=>
            (string)c.GetType().GetProperty("Character")!.GetValue(c)! == "Pilot A");
        var esiRows=(IReadOnlyList<MiningHoldSnapshots.Row>)orcaCardEsi.GetType().GetProperty("HoldRows")!.GetValue(orcaCardEsi)!;
        Check(esiRows.Count==1 && esiRows[0].Label=="Mining" &&
              esiRows[0].VolumeText.StartsWith("Cached:") &&
              !esiRows[0].CanReset && esiRows[0].Detail.Contains("transfers from other ships"),
            "Orca shows labeled cached ESI mining inventory without Fleet Hangar");
        prefs.ShowMiningHolds=false;
        typeof(MiningFleetOverviewWindow).GetMethod("RefreshCards", flags)!.Invoke(window, null);
        Check(items.Items.Cast<object>().All(c=>(Visibility)c.GetType()
            .GetProperty("HoldVisibility")!.GetValue(c)! == Visibility.Collapsed),
            "Hold visibility toggle hides all bars while keeping mining telemetry");
        window.Close();
    }
}

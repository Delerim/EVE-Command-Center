using EveCommandCenter.Models;
using EveCommandCenter.Services;

internal static partial class Program
{
    private static void CheckOperationsLedger()
    {
        var persisted = new AppSettings { OperationsMinerGroups = new() { ["Mining team"] = new() { "Ledger pilot" } }, OperationsSoloMiners = new() { "Solo pilot" } };
        var roundtrip = System.Text.Json.JsonSerializer.Deserialize<AhkConfigRoot>(System.Text.Json.JsonSerializer.Serialize(AhkConfigRoot.FromAppSettings(persisted)))!.ToAppSettings();
        Check(roundtrip.OperationsMinerGroups["Mining team"].Contains("Ledger pilot") && roundtrip.OperationsSoloMiners.Contains("Solo pilot"), "Ledger groups and solo overrides survive actual config serialization");

        var now =
            new DateTimeOffset(
                2026,
                9,
                21,
                12,
                0,
                0,
                TimeSpan.Zero);

        var settings =
            new AppSettings
            {
                AccountCharacterMap =
                    new Dictionary<string, List<string>>
                    {
                        ["100"] =
                            new()
                            {
                                "1",
                                "2"
                            }
                    },
                AccountLabels =
                    new Dictionary<string, string>
                    {
                        ["100"] =
                            "Automatic Account"
                    },
                OperationsMinerGroups =
                    new Dictionary<string, List<string>>
                    {
                        ["Niko Fleet"] =
                            new()
                            {
                                "Miner One",
                                "External Corp Miner"
                            }
                    },
                OperationsSoloMiners =
                    new()
                    {
                        "Solo Corp Miner"
                    }
            };

        var pilots =
            new[]
            {
                new EvePilotProfile
                {
                    CharacterId = 1,
                    CharacterName = "Miner One"
                },
                new EvePilotProfile
                {
                    CharacterId = 2,
                    CharacterName = "Miner Two"
                }
            };

        var observerState = new MoonReportState
        {
            LedgerCorporationId = 42,
            CharacterNames = new() { [1] = "Miner One", [99] = "External Corp Miner" },
            LedgerHistory = new()
            {
                ["moon1"] = new() { ObserverId = 10, CharacterId = 99, RecordedCorporationId = 42, TypeId = 1, Date = now.UtcDateTime.Date, Quantity = 100, VolumeM3 = 1000, OreName = "Zeolites" },
                ["moon2"] = new() { ObserverId = 20, CharacterId = 99, RecordedCorporationId = 42, TypeId = 1, Date = now.UtcDateTime.Date, Quantity = 50, VolumeM3 = 500, OreName = "Zeolites" },
                ["unknown"] = new() { ObserverId = 20, CharacterId = 123, RecordedCorporationId = 42, TypeId = 1, Date = now.UtcDateTime.Date, Quantity = 7, VolumeM3 = 70, OreName = "Zeolites" },
                ["other"] = new() { ObserverId = 20, CharacterId = 44, RecordedCorporationId = 43, TypeId = 1, Date = now.UtcDateTime.Date, Quantity = 99, OreName = "Zeolites" },
                ["old"] = new() { ObserverId = 20, CharacterId = 99, RecordedCorporationId = 42, TypeId = 1, Date = now.UtcDateTime.Date.AddDays(-1), Quantity = 500, OreName = "Zeolites" }
            }
        };
        var observerRows = MoonReportService.BuildCorporationMiningRows(observerState, 42, now.UtcDateTime.Date, now.UtcDateTime.Date);
        Check(observerRows.Count == 2 && observerRows.Single(r => r.Character == "External Corp Miner").Units == 150 &&
            observerRows.Any(r => r.Character == "Character 123"), "Corporation observers include unlinked miners, aggregate across moons, preserve unresolved IDs and filter corporation/date");
        var missingQuote = OperationsLedgerService.Build(settings, pilots, observerRows, Array.Empty<ContractRow>(), _ => 0m);
        Check(missingQuote.Rows.Count == 2 && missingQuote.Rows.All(r => r.MinedText == "N/A" && r.CoverageText == "N/A") &&
            missingQuote.Rows.Sum(r => r.MinedVolumeM3) == 1570, "Missing prices preserve all observer miners and volume without claiming coverage");
        Check(missingQuote.UnresolvedCharacterIds.SequenceEqual(new long[] { 123 }) && missingQuote.MissingPriceOres.SequenceEqual(new[] { "Zeolites" }) &&
            missingQuote.UnpricedVolumeM3 == 1570 && missingQuote.MiningOnlyGroups == 2 && missingQuote.Rows.All(r => r.RequiresReview),
            "Reconciliation retains missing character IDs, missing price names and unpriced volume");
        var legacyCoverage = OperationsLedgerService.BuildCorporationMiningCoverage(observerState, 42, now.UtcDateTime.Date, now.UtcDateTime.Date, now);
        Check(legacyCoverage.CurrentObserverCount == null && legacyCoverage.ObserversInRange == 2 && legacyCoverage.RecordedDaysInRange == 1 &&
            legacyCoverage.FirstRecordedDay == now.UtcDateTime.Date.AddDays(-1), "Legacy history is retained but current observer completeness is unknown");
        observerState.LedgerObserverListCorporationId = 42;
        observerState.LedgerObserverListCheckedUtc = now.AddMinutes(-20);
        observerState.LedgerObserverIds = new() { 10, 20, 30 };
        observerState.LedgerCheckedUtc[10] = now.AddHours(-2);
        observerState.LedgerNextCheck[10] = now.AddMinutes(-30);
        observerState.LedgerCheckedUtc[20] = now.AddMinutes(-10);
        observerState.LedgerFailures[30] = "test";
        var quality = OperationsLedgerService.BuildCorporationMiningCoverage(observerState, 42, now.UtcDateTime.Date, now.UtcDateTime.Date, now);
        Check(quality.CurrentObserverCount == 3 && quality.CheckedObservers == 2 && quality.PendingObservers == 1 &&
            quality.FailedObservers == 1 && quality.OverdueObservers == 1, "Observer list counts unchecked, retry and overdue records without fabricating historical coverage");
        Check(OperationsLedgerService.BuildCorporationMiningCoverage(observerState, 43, now.UtcDateTime.Date, now.UtcDateTime.Date, now).CurrentObserverCount == null,
            "Do not reuse observer coverage for another corporation");
        var groupedMoon = MoonReportService.GroupLedgerRows(settings, pilots, new MoonLedgerRowView[]
        {
            new() { CharacterId = 1, CharacterName = "Miner One", CorporationName = "Corp", Quantity = 10, VolumeM3 = 100, EstimatedIsk = 20 },
            new() { CharacterId = 99, CharacterName = "External Corp Miner", CorporationName = "Corp", Quantity = 15, VolumeM3 = 150, EstimatedIsk = 30 },
            new() { CharacterId = 2, CharacterName = "Miner Two", CorporationName = "Corp", Quantity = 5, VolumeM3 = 50, EstimatedIsk = 10 }
        });
        Check(groupedMoon.Count == 2 && groupedMoon.Single(r => r.CharacterName == "Niko Fleet").Quantity == 25 &&
            groupedMoon.Sum(r => r.VolumeM3) == 300 && groupedMoon.Sum(r => r.EstimatedIsk) == 60,
            "Moon grouping reuses account overrides and preserves quantity, volume and value");

        var mining =
            new[]
            {
                new MiningAggregateRow
                {
                    DayKey = "2026-09-21",
                    Character = "Miner One",
                    Ore = "Zeolites",
                    Units = 100
                },
                new MiningAggregateRow
                {
                    DayKey = "2026-09-21",
                    Character = "Miner Two",
                    Ore = "Zeolites",
                    Units = 50
                }
            };

        ContractRow Buyback(
            long id,
            string issuer,
            decimal price,
            string status = "finished",
            string type = "item_exchange",
            bool janice = true,
            long corporation = 42) =>
            new()
            {
                CorporationId = corporation,
                Issuer = issuer,
                JaniceUrl =
                    janice
                        ? "https://janice.e-351.com/a/test"
                        : null,
                Contract =
                    new CorporationContract
                    {
                        Id = id,
                        IssuerId = id + 1000,
                        AssigneeId = corporation,
                        Type = type,
                        Status = status,
                        Accepted = now,
                        Price = price,
                        Issued = now.AddMinutes(-10)
                    }
            };

        var history =
            new[]
            {
                Buyback(
                    1,
                    "Miner One",
                    700),
                Buyback(
                    2,
                    "External Corp Miner",
                    300),
                Buyback(
                    3,
                    "Solo Corp Miner",
                    200),
                Buyback(
                    4,
                    "Miner Two",
                    999,
                    status: "outstanding"),
                Buyback(
                    5,
                    "Miner Two",
                    888,
                    janice: false),
                Buyback(
                    6,
                    "Miner Two",
                    777,
                    type: "courier")
            };

        IReadOnlyList<ContractRow> qualifying =
            BuybackReport.Qualifying(
                history,
                42,
                new DateTime(
                    2026,
                    9,
                    1),
                new DateTime(
                    2026,
                    10,
                    1));

        Check(
            qualifying.Count == 3,
            "Account Ledger reuses Buyback Report filtering and rejects outstanding, non-Janice and non-item-exchange contracts");

        OperationsLedgerSummary summary =
            OperationsLedgerService.Build(
                settings,
                pilots,
                mining,
                qualifying,
                _ => 10m);

        OperationsLedgerRow manual =
            summary.Rows.Single(row =>
                row.Group ==
                "Niko Fleet");

        OperationsLedgerRow automatic =
            summary.Rows.Single(row =>
                row.Group ==
                "Automatic Account");

        OperationsLedgerRow solo =
            summary.Rows.Single(row =>
                row.Group ==
                "Solo - Solo Corp Miner");

        Check(
            manual.MinedBuybackValue == 1000m &&
            manual.ContractedBackValue == 1000m &&
            manual.BuybackContracts == 2 &&
            manual.Characters.Contains("External Corp Miner"),
            "Manual miner groups combine local alts with external corporation miners");

        Check(
            automatic.MinedBuybackValue == 500m &&
            automatic.ContractedBackValue == 0m,
            "Characters without a manual override still use learned EVE-account grouping");

        Check(
            solo.ContractedBackValue == 200m &&
            solo.MinedBuybackValue == 0m &&
            solo.CoverageText == "N/A" &&
            solo.DifferenceText == "N/A",
            "Solo corporation miners remain separate and never fake 100 percent mining coverage");

        Check(summary.MiningOnlyGroups == 1 && summary.BuybackOnlyGroups == 1 && solo.RequiresReview &&
            !manual.RequiresReview && automatic.EvidenceText.Contains("Mining only"),
            "Mining-only and buyback-only groups are distinguishable without asserting a debt");
        Check(
            manual.CoverageText == "100.0%" &&
            summary.UncontractedValue == 500m,
            "Uncontracted estimate counts only recorded mining gaps");

        Check(
            OperationsLedgerRow.FormatIsk(
                122_765_632_746m) ==
            "122.77b ISK",
            "Operations Ledger uses compact readable ISK totals");
    }
}
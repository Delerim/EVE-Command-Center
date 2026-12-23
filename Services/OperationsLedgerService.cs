using EveCommandCenter.Models;

namespace EveCommandCenter.Services;

/// <summary>
/// Additive correlation over existing Mining and Contracts data. Manual
/// reporting groups may contain any corporation miner by character name.
/// Explicit solo markers override automatic EVE-account grouping.
/// </summary>
public static class OperationsLedgerService
{
    public static OperationsLedgerSummary Build(
        AppSettings settings,
        IReadOnlyList<EvePilotProfile> pilots,
        IReadOnlyList<MiningAggregateRow> mining,
        IReadOnlyList<ContractRow> qualifyingBuybacks,
        Func<string, decimal> buybackUnitPrice)
    {
        var nameById =
            pilots
                .GroupBy(
                    pilot =>
                        pilot.CharacterId)
                .ToDictionary(
                    group =>
                        group.Key.ToString(),
                    group =>
                        group.First().CharacterName,
                    StringComparer.OrdinalIgnoreCase);

        var accountByCharacter =
            new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);

        var accountMembers =
            new Dictionary<string, HashSet<string>>(
                StringComparer.OrdinalIgnoreCase);

        foreach (var pair in settings.AccountCharacterMap)
        {
            var members =
                new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

            foreach (string characterId in
                     pair.Value ??
                     new List<string>())
            {
                if (!nameById.TryGetValue(
                        characterId,
                        out string? name) ||
                    string.IsNullOrWhiteSpace(name))
                    continue;

                members.Add(name);
                accountByCharacter[name] =
                    pair.Key;
            }

            if (members.Count > 0)
                accountMembers[pair.Key] =
                    members;
        }

        var manualGroupByCharacter =
            new Dictionary<string, string>(
                StringComparer.OrdinalIgnoreCase);

        var manualMembers =
            new Dictionary<string, HashSet<string>>(
                StringComparer.OrdinalIgnoreCase);

        foreach (var pair in
                 settings.OperationsMinerGroups
                     .OrderBy(
                         pair =>
                             pair.Key,
                         StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(pair.Key))
                continue;

            string group =
                pair.Key.Trim();

            var members =
                new HashSet<string>(
                    StringComparer.OrdinalIgnoreCase);

            foreach (string raw in
                     pair.Value ??
                     new List<string>())
            {
                string name =
                    raw?.Trim() ??
                    "";

                if (name.Length == 0)
                    continue;

                members.Add(name);

                if (!manualGroupByCharacter.ContainsKey(name))
                    manualGroupByCharacter[name] =
                        group;
            }

            manualMembers[group] =
                members;
        }

        var solo =
            new HashSet<string>(
                settings.OperationsSoloMiners
                    .Where(name =>
                        !string.IsNullOrWhiteSpace(name))
                    .Select(name =>
                        name.Trim()),
                StringComparer.OrdinalIgnoreCase);

        string KeyFor(string character)
        {
            string name =
                character.Trim();

            if (manualGroupByCharacter.TryGetValue(
                    name,
                    out string? manual))
                return "manual:" +
                       manual;

            if (solo.Contains(name))
                return "solo:" +
                       name;

            if (accountByCharacter.TryGetValue(
                    name,
                    out string? account))
                return "account:" +
                       account;

            return "character:" +
                   name;
        }

        string LabelFor(
            string key,
            IEnumerable<string> members)
        {
            if (key.StartsWith(
                    "manual:",
                    StringComparison.OrdinalIgnoreCase))
                return key["manual:".Length..];

            if (key.StartsWith(
                    "solo:",
                    StringComparison.OrdinalIgnoreCase))
                return "Solo - " +
                       key["solo:".Length..];

            if (key.StartsWith(
                    "account:",
                    StringComparison.OrdinalIgnoreCase))
            {
                string id =
                    key["account:".Length..];

                if (settings.AccountLabels.TryGetValue(
                        id,
                        out string? label) &&
                    !string.IsNullOrWhiteSpace(label))
                    return label.Trim();

                string[] names =
                    members
                        .Where(name =>
                            !string.IsNullOrWhiteSpace(name))
                        .OrderBy(
                            name =>
                                name,
                            StringComparer.OrdinalIgnoreCase)
                        .Take(3)
                        .ToArray();

                return names.Length > 0
                    ? string.Join(
                        " / ",
                        names)
                    : "Account " +
                      id;
            }

            return "Unassigned - " +
                   key["character:".Length..];
        }

        string KindFor(string key)
        {
            if (key.StartsWith(
                    "manual:",
                    StringComparison.OrdinalIgnoreCase))
                return "MANUAL GROUP";

            if (key.StartsWith(
                    "solo:",
                    StringComparison.OrdinalIgnoreCase))
                return "SOLO";

            if (key.StartsWith(
                    "account:",
                    StringComparison.OrdinalIgnoreCase))
                return "AUTO ACCOUNT";

            return "UNASSIGNED";
        }

        var unresolvedByGroup = new Dictionary<string, HashSet<long>>(StringComparer.OrdinalIgnoreCase);
        var unpricedOresByGroup = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var unpricedVolume = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var minedUnits = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var minedVolumes = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        var unpricedUnits = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

        var minedByGroup =
            new Dictionary<string, decimal>(
                StringComparer.OrdinalIgnoreCase);

        var membersByGroup =
            new Dictionary<string, HashSet<string>>(
                StringComparer.OrdinalIgnoreCase);

        foreach (MiningAggregateRow row in mining)
        {
            if (string.IsNullOrWhiteSpace(row.Character) ||
                string.IsNullOrWhiteSpace(row.Ore) ||
                row.Units <= 0)
                continue;

            string key =
                KeyFor(row.Character);

            if (!membersByGroup.TryGetValue(
                    key,
                    out var members))
                membersByGroup[key] =
                    members =
                        new HashSet<string>(
                            StringComparer.OrdinalIgnoreCase);

            members.Add(
                row.Character.Trim());

            decimal unit =
                Math.Max(
                    0m,
                    buybackUnitPrice(
                        row.Ore));

            minedUnits[key] = minedUnits.GetValueOrDefault(key) + row.Units;
            minedVolumes[key] = minedVolumes.GetValueOrDefault(key) + row.VolumeM3;
            if (row.ObserverCharacterNameResolved == false && row.ObserverCharacterId is long unresolved)
            {
                if (!unresolvedByGroup.TryGetValue(key, out var ids)) unresolvedByGroup[key] = ids = new();
                ids.Add(unresolved);
            }
            if (unit <= 0)
            {
                unpricedUnits[key] = unpricedUnits.GetValueOrDefault(key) + row.Units;
                unpricedVolume[key] = unpricedVolume.GetValueOrDefault(key) + row.VolumeM3;
                if (!unpricedOresByGroup.TryGetValue(key, out var missing)) unpricedOresByGroup[key] = missing = new(StringComparer.OrdinalIgnoreCase);
                missing.Add(row.Ore);
            }

            decimal value =
                (decimal)row.Units *
                unit;

            minedByGroup[key] =
                minedByGroup.GetValueOrDefault(key) +
                value;
        }

        var contractedByGroup =
            new Dictionary<string, decimal>(
                StringComparer.OrdinalIgnoreCase);

        var contractCountByGroup =
            new Dictionary<string, int>(
                StringComparer.OrdinalIgnoreCase);

        var lastBuybackByGroup =
            new Dictionary<string, DateTimeOffset>(
                StringComparer.OrdinalIgnoreCase);

        foreach (ContractRow row in qualifyingBuybacks)
        {
            if (!row.Contract.Price.HasValue ||
                row.Contract.Price.Value <= 0 ||
                string.IsNullOrWhiteSpace(row.Issuer))
                continue;

            string issuer =
                row.Issuer.Trim();

            string key =
                KeyFor(issuer);

            if (!membersByGroup.TryGetValue(
                    key,
                    out var members))
                membersByGroup[key] =
                    members =
                        new HashSet<string>(
                            StringComparer.OrdinalIgnoreCase);

            members.Add(issuer);

            contractedByGroup[key] =
                contractedByGroup.GetValueOrDefault(key) +
                row.Contract.Price.Value;

            contractCountByGroup[key] =
                contractCountByGroup.GetValueOrDefault(key) +
                1;

            DateTimeOffset accepted =
                row.Contract.Accepted ??
                row.Contract.Completed ??
                row.Contract.Issued;

            if (!lastBuybackByGroup.TryGetValue(
                    key,
                    out DateTimeOffset current) ||
                accepted > current)
                lastBuybackByGroup[key] =
                    accepted;
        }

        string[] keys =
            minedByGroup.Keys
                .Concat(
                    contractedByGroup.Keys)
                .Distinct(
                    StringComparer.OrdinalIgnoreCase)
                .ToArray();

        var rows =
            keys
                .Select(key =>
                {
                    HashSet<string> members =
                        membersByGroup.TryGetValue(
                            key,
                            out var actual)
                            ? actual
                            : new HashSet<string>(
                                StringComparer.OrdinalIgnoreCase);

                    string[] activeCharacters = members.ToArray();
                    if (key.StartsWith(
                            "manual:",
                            StringComparison.OrdinalIgnoreCase))
                    {
                        string group =
                            key["manual:".Length..];

                        if (manualMembers.TryGetValue(
                                group,
                                out var known))
                            members.UnionWith(known);
                    }
                    else if (key.StartsWith(
                                 "account:",
                                 StringComparison.OrdinalIgnoreCase))
                    {
                        string id =
                            key["account:".Length..];

                        if (accountMembers.TryGetValue(
                                id,
                                out var known))
                            members.UnionWith(known);
                    }

                    return new OperationsLedgerRow
                    {
                        GroupKey = key,
                        Group =
                            LabelFor(
                                key,
                                members),
                        GroupKind =
                            KindFor(key),
                        Characters =
                            string.Join(
                                ", ",
                                members.OrderBy(
                                    name =>
                                        name,
                                    StringComparer.OrdinalIgnoreCase)),
                        ActiveCharacters = activeCharacters,
                        MinedUnits = minedUnits.GetValueOrDefault(key),
                        MinedVolumeM3 = minedVolumes.GetValueOrDefault(key),
                        UnpricedUnits = unpricedUnits.GetValueOrDefault(key),
                        UnpricedVolumeM3 = unpricedVolume.GetValueOrDefault(key),
                        UnpricedOres = unpricedOresByGroup.TryGetValue(key, out var missing) ? missing.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToArray() : Array.Empty<string>(),
                        UnresolvedCharacterIds = unresolvedByGroup.TryGetValue(key, out var ids) ? ids.Order().ToArray() : Array.Empty<long>(),
                        MinedBuybackValue =
                            minedByGroup.GetValueOrDefault(key),
                        ContractedBackValue =
                            contractedByGroup.GetValueOrDefault(key),
                        BuybackContracts =
                            contractCountByGroup.GetValueOrDefault(key),
                        LastBuyback =
                            lastBuybackByGroup.TryGetValue(
                                key,
                                out DateTimeOffset last)
                                ? last
                                : null
                    };
                })
                .OrderByDescending(row =>
                    Math.Max(
                        row.MinedBuybackValue,
                        row.ContractedBackValue))
                .ThenBy(
                    row =>
                        row.Group,
                    StringComparer.OrdinalIgnoreCase)
                .ToArray();

        return new OperationsLedgerSummary
        {
            Rows = rows
        };
    }

    public static CorporationMiningCoverage BuildCorporationMiningCoverage(
        MoonReportState state, long corporationId, DateTime from, DateTime to, DateTimeOffset now, string? warning = null)
    {
        if (corporationId <= 0 || (state.LedgerCorporationId > 0 && state.LedgerCorporationId != corporationId))
            return new CorporationMiningCoverage { Warning = "No observer archive for the selected corporation." };
        var records = state.LedgerHistory.Values.Where(r => r.RecordedCorporationId == corporationId && r.Quantity > 0).ToArray();
        var inRange = records.Where(r => r.Date.Date >= from.Date && r.Date.Date <= to.Date).ToArray();
        bool listKnown = state.LedgerObserverListCorporationId == corporationId &&
            state.LedgerObserverListCheckedUtc is DateTimeOffset listAt && listAt <= now.AddMinutes(5);
        var ids = listKnown ? state.LedgerObserverIds.ToArray() : Array.Empty<long>();
        bool Checked(long id) => state.LedgerCheckedUtc.TryGetValue(id, out var last) && last <= now.AddMinutes(5);
        bool Overdue(long id) => Checked(id) &&
            (state.LedgerNextCheck.TryGetValue(id, out var due) ? now > due.AddMinutes(10) : now - state.LedgerCheckedUtc[id] > TimeSpan.FromHours(2));
        return new CorporationMiningCoverage
        {
            FirstRecordedDay = records.Select(r => (DateTime?)r.Date.Date).Min(),
            LastRecordedDay = records.Select(r => (DateTime?)r.Date.Date).Max(),
            RecordedDaysInRange = inRange.Select(r => r.Date.Date).Distinct().Count(),
            ObserversInRange = inRange.Select(r => r.ObserverId).Distinct().Count(),
            CurrentObserverCount = listKnown ? ids.Length : null,
            CheckedObservers = ids.Count(Checked),
            PendingObservers = ids.Count(id => !Checked(id)),
            FailedObservers = ids.Count(state.LedgerFailures.ContainsKey),
            OverdueObservers = ids.Count(Overdue),
            ObserverListCheckedUtc = listKnown ? state.LedgerObserverListCheckedUtc : null,
            ObserverListStale = listKnown && now - state.LedgerObserverListCheckedUtc!.Value > TimeSpan.FromHours(2),
            Warning = warning
        };
    }
}
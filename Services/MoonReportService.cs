using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using EveCommandCenter.Models;

namespace EveCommandCenter.Services;

public sealed class MoonReportService : IDisposable
{
    public const int SchemaVersion = 7;
    public const string FuelAssetsScope = "esi-assets.read_corporation_assets.v1";
    public const string MiningScope =
        "esi-industry.read_corporation_mining.v1";
    public const string StructureScope =
        "esi-corporations.read_structures.v1";

    private const string EsiBase = "https://esi.evetech.net/latest";
    private const double PullM3PerHour = 30000.0;
    private const double AlertFloorM3 = 1000.0;
    // Historical moon pulls, ledger and mined volumes are permanent local records.

    private readonly MiningMarketService _market = new();
    private readonly EveSsoService _sso;
    private readonly HttpClient _http;
    private readonly JsonSerializerOptions _json;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly string _stateFile;
    private MoonReportState _state;

    public MoonReportService(EveSsoService sso, string? stateDirectory = null)
    {
        _sso = sso;
        _http = EsiHttp.CreateClient();
        _http.DefaultRequestHeaders.UserAgent.ParseAdd(
            "EVE-Command-Center-Moon-Report/0.7");
        _http.DefaultRequestHeaders.TryAddWithoutValidation(
            "X-Compatibility-Date", "2026-08-25");

        _json = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            WriteIndented = true
        };

        string root = stateDirectory ?? Path.Combine(
            Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData),
            "EVE Command Center", "MoonReport");
        Directory.CreateDirectory(root);
        _stateFile = Path.Combine(root, "moon-report.json");
        _state = LoadState();
        NormalizeState();
        // Moon inventories are never loaded from application-bundled audit data.
        RebuildPullMinedTotals();
    }

    public IReadOnlyList<MoonOperatingAlert> OperatingAlerts { get; private set; } = Array.Empty<MoonOperatingAlert>();
    public string? LedgerWarning { get; private set; }

    public bool DesktopNotificationsEnabled => _state.DesktopNotificationsEnabled;

    public async Task SetDesktopNotificationsAsync(bool enabled)
    {
        await _gate.WaitAsync();
        try { _state.DesktopNotificationsEnabled = enabled; await SaveStateAsync(); }
        finally { _gate.Release(); }
    }

    public event Action? Refreshed;

    private readonly Dictionary<string, DateTimeOffset> _pageExpiry = new();
    public DateTimeOffset NextRefreshUtc { get; private set; }
    public string LedgerFreshness => _state.LedgerCheckedUtc.Count == 0 ? "Ledger has not completed a check yet" : "Oldest ledger check: " + _state.LedgerCheckedUtc.Values.Min().ToLocalTime().ToString("dd MMM HH:mm") + ($" | {_state.LedgerFailures.Count} pending retries") + (LedgerWarning == null ? "" : " | " + LedgerWarning);
    public long SelectedCharacterId => _state.SelectedCharacterId;

    public static bool HasRequiredScopes(EvePilotProfile pilot)
    {
        var scopes = pilot.Scopes ?? Array.Empty<string>();
        return scopes.Contains(MiningScope, StringComparer.OrdinalIgnoreCase) &&
               scopes.Contains(StructureScope, StringComparer.OrdinalIgnoreCase);
    }

    public async Task SelectPilotAsync(long characterId)
    {
        if (_state.SelectedCharacterId == characterId) return;
        await _gate.WaitAsync();
        try
        {
            if (_state.SelectedCharacterId != characterId && _state.SelectedCharacterId > 0)
            {
                // Keep each reader's saved history separate when changing corporations/toons.
                string root = Path.GetDirectoryName(_stateFile)!;
                await File.WriteAllTextAsync(Path.Combine(root, $"moon-reader-{_state.SelectedCharacterId}.json"), JsonSerializer.Serialize(_state, _json));
                string archive = Path.Combine(root, $"moon-reader-{characterId}.json");
                _state = File.Exists(archive)
                    ? JsonSerializer.Deserialize<MoonReportState>(await File.ReadAllTextAsync(archive), _json) ?? new()
                    : new MoonReportState();
                NormalizeState();
                // Moon inventories are never loaded from application-bundled audit data.
                RebuildPullMinedTotals();
            }
            _state.SelectedCharacterId = characterId;
            await SaveStateAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public IReadOnlyList<MoonDrillRow> GetDrillSchedule() =>
        MoonDrillSchedule.Build(_state, DateTimeOffset.UtcNow);

    public MoonReportSnapshot GetSnapshot() => BuildSnapshot(DateTimeOffset.UtcNow);

    // Account Ledger uses the same archived observer records as Moon Operations.
    // Date bounds are inclusive UTC calendar dates, not fracture dates or local game-log days.
    public IReadOnlyList<MiningAggregateRow> GetCorporationMiningRange(long corporationId, DateTime from, DateTime to) =>
        BuildCorporationMiningRows(_state, corporationId, from, to);

    public CorporationMiningCoverage GetCorporationMiningCoverage(long corporationId, DateTime from, DateTime to) =>
        OperationsLedgerService.BuildCorporationMiningCoverage(_state, corporationId, from, to, DateTimeOffset.UtcNow, LedgerWarning);

    public DateTime? GetCorporationMiningEarliestDate(long corporationId)
    {
        if (corporationId <= 0 || (_state.LedgerCorporationId > 0 && _state.LedgerCorporationId != corporationId)) return null;
        return _state.LedgerHistory.Values.Where(r => r.RecordedCorporationId == corporationId && r.Quantity > 0)
            .Select(r => (DateTime?)r.Date.Date).Min();
    }

    public static IReadOnlyList<MiningAggregateRow> BuildCorporationMiningRows(MoonReportState state, long corporationId, DateTime from, DateTime to)
    {
        if (corporationId <= 0 || (state.LedgerCorporationId > 0 && state.LedgerCorporationId != corporationId))
            return Array.Empty<MiningAggregateRow>();
        return state.LedgerHistory.Values
            .Where(r => r.RecordedCorporationId == corporationId && r.Quantity > 0 &&
                r.Date.Date >= from.Date && r.Date.Date <= to.Date)
            .GroupBy(r => new { Day = r.Date.Date, r.CharacterId, r.TypeId })
            .Select(g => new MiningAggregateRow
            {
                DayKey = g.Key.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                ObserverCharacterId = g.Key.CharacterId,
                ObserverCharacterNameResolved = state.CharacterNames.TryGetValue(g.Key.CharacterId, out var resolvedName) && !string.IsNullOrWhiteSpace(resolvedName),
                Character = state.CharacterNames.TryGetValue(g.Key.CharacterId, out var name) && !string.IsNullOrWhiteSpace(name)
                    ? name : $"Character {g.Key.CharacterId}",
                Ore = g.Select(r => r.OreName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? $"Type {g.Key.TypeId}",
                Units = g.Sum(r => (double)r.Quantity),
                VolumeM3 = g.Sum(r => r.VolumeM3)
            }).OrderBy(r => r.DayKey).ThenBy(r => r.Character, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public static IReadOnlyList<MoonLedgerRowView> GroupLedgerRows(AppSettings settings, IReadOnlyList<EvePilotProfile> pilots,
        IReadOnlyList<MoonLedgerRowView> rows)
    {
        // Use the identical manual/solo/automatic precedence as Account Ledger.
        var groups = OperationsLedgerService.Build(settings, pilots, rows.Select(r => new MiningAggregateRow
        {
            Character = r.CharacterName, Ore = "Moon ledger", Units = 1
        }).ToArray(), Array.Empty<ContractRow>(), _ => 1m).Rows;
        var membership = groups.SelectMany(g => g.ActiveCharacters.Select(n => (Name: n, Group: g)))
            .ToDictionary(x => x.Name, x => x.Group, StringComparer.OrdinalIgnoreCase);
        return rows.GroupBy(r => membership[r.CharacterName].GroupKey, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var group = membership[g.First().CharacterName];
                var names = g.Select(r => r.CharacterName).Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(n => n, StringComparer.OrdinalIgnoreCase);
                double zeo = g.Sum(r => r.ZeolitesM3), syl = g.Sum(r => r.SylviteM3),
                    bit = g.Sum(r => r.BitumensM3), coe = g.Sum(r => r.CoesiteM3);
                long quantity = g.Sum(r => r.Quantity);
                double volume = g.Sum(r => r.VolumeM3), isk = g.Sum(r => r.EstimatedIsk);
                return new MoonLedgerRowView
                {
                    CharacterName = group.GroupKind == "UNASSIGNED" ? g.First().CharacterName : group.Group,
                    MinerNames = string.Join(", ", names),
                    CorporationName = string.Join(", ", g.Select(r => r.CorporationName).Distinct(StringComparer.OrdinalIgnoreCase)),
                    Quantity = quantity, VolumeM3 = volume, EstimatedIsk = isk,
                    ZeolitesM3 = zeo, SylviteM3 = syl, BitumensM3 = bit, CoesiteM3 = coe,
                    QuantityText = FormatCompact(quantity), VolumeText = FormatM3(volume), IskText = FormatIsk(isk),
                    OreBreakdown = OreBreakdown(zeo, syl, bit, coe)
                };
            }).OrderByDescending(r => r.VolumeM3).ThenBy(r => r.CharacterName, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public MoonIntelligenceReport GetIntelligenceReport(string period, DateTimeOffset now, MoonReportSnapshot? existing = null)
    {
        var snapshot = existing ?? BuildSnapshot(now);
        return MoonOperationsIntelligence.Build(_state, snapshot,
            MoonDrillSchedule.Build(_state, now), now, period,
            pull => VisiblePull(pull) && !pull.OutcomeUnobserved && ProfileFor(pull).ProfileConfigured,
            (pull, family) => Remaining(pull, ProfileFor(pull), family));
    }

    public async Task<MoonReportSnapshot> RefreshAsync(
        EvePilotProfile pilot,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (!HasRequiredScopes(pilot))
        {
            throw new InvalidOperationException(
                $"{pilot.CharacterName} was connected without the moon report " +
                "permissions. Use RECONNECT / ADD and authorize the new scopes.");
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            progress?.Report("Refreshing the selected ESI token...");
            string token = await _sso.GetAccessTokenForAsync(
                pilot, cancellationToken);

            progress?.Report("Finding the character corporation...");
            EsiCharacterPublic character =
                await GetPublicAsync<EsiCharacterPublic>(
                    $"/characters/{pilot.CharacterId}/",
                    cancellationToken);

            if (character.CorporationId <= 0)
                throw new InvalidOperationException(
                    "ESI did not return a corporation for the selected character.");

            long corporationId = character.CorporationId;
            if (_state.LedgerCorporationId != 0 && _state.LedgerCorporationId != corporationId)
            {
                // Preserve archived mining, but never reuse another corporation's observer freshness.
                _state.LedgerCheckedUtc.Clear();
                _state.LedgerNextCheck.Clear();
                _state.LedgerFailures.Clear();
                _state.LedgerObserverIds.Clear();
                _state.LedgerObserverListCheckedUtc = null;
                _state.LedgerObserverListCorporationId = 0;
            }
            _state.LedgerCorporationId = corporationId;

            progress?.Report("Loading moon drill schedules...");
            List<EsiMoonExtraction> extractions;
            try
            {
                extractions = await GetPagedAsync<EsiMoonExtraction>(
                    $"/corporation/{corporationId}/mining/extractions/",
                    token,
                    cancellationToken);
            }
            catch (EsiRequestException ex) when (
                ex.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new InvalidOperationException(
                    "The selected character needs the Station Manager corporation " +
                    "role to read moon extraction schedules.", ex);
            }

            progress?.Report("Loading corporation structures...");
            List<EsiCorporationStructure> structures;
            try
            {
                structures = await GetPagedAsync<EsiCorporationStructure>(
                    $"/corporations/{corporationId}/structures/",
                    token,
                    cancellationToken);
            }
            catch (EsiRequestException ex) when (
                ex.StatusCode == HttpStatusCode.Forbidden)
            {
                throw new InvalidOperationException(
                    "The selected character needs the Station Manager corporation " +
                    "role to read corporation structure names.", ex);
            }

            try { await UpdateFuelAsync(structures, corporationId, pilot, token, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { EsiDiagnostics.Write("Fuel refresh deferred: " + ex.GetType().Name); }
            var structureMap = structures.ToDictionary(
                item => item.StructureId);

            await UpdateExtractionsAsync(
                extractions,
                structureMap,
                progress,
                cancellationToken);

            await UpdateIdleDrillsAsync(
                structures,
                extractions.Select(item => item.StructureId).ToHashSet(),
                cancellationToken);

            progress?.Report("Loading corporation mining observers...");
            List<EsiMiningObserver> observers;
            LedgerWarning = null;
            try
            {
                observers = await GetPagedAsync<EsiMiningObserver>(
                    $"/corporation/{corporationId}/mining/observers/",
                    token,
                    cancellationToken);
            }
            catch (EsiRequestException ex) when (
                ex.StatusCode == HttpStatusCode.Forbidden)
            {
                LedgerWarning = "Mining ledger unavailable: this character needs the Accountant corporation role. Ore estimates may omit mining.";
                observers = new();
            }

            if (LedgerWarning == null)
            {
                var currentIds = observers.Select(o => o.ObserverId).ToHashSet();
                _state.LedgerObserverIds = currentIds;
                _state.LedgerObserverListCorporationId = corporationId;
                _state.LedgerObserverListCheckedUtc = DateTimeOffset.UtcNow;
                foreach (var id in _state.LedgerCheckedUtc.Keys.Where(id => !currentIds.Contains(id)).ToArray()) _state.LedgerCheckedUtc.Remove(id);
                foreach (var id in _state.LedgerNextCheck.Keys.Where(id => !currentIds.Contains(id)).ToArray()) _state.LedgerNextCheck.Remove(id);
                foreach (var id in _state.LedgerFailures.Keys.Where(id => !currentIds.Contains(id)).ToArray()) _state.LedgerFailures.Remove(id);
            }
            int observerIndex = 0;
            foreach (EsiMiningObserver observer in observers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                observerIndex++;
                progress?.Report(
                    $"Reading mining ledger {observerIndex:N0} of " +
                    $"{observers.Count:N0}...");

                if (_state.LedgerNextCheck.GetValueOrDefault(observer.ObserverId) > DateTimeOffset.UtcNow) continue;
                string path = $"/corporation/{corporationId}/mining/observers/{observer.ObserverId}/";
                try
                {
                    var ledger = await GetPagedAsync<EsiMiningLedgerEntry>(path, token, cancellationToken);
                    await ApplyLedgerAsync(observer.ObserverId, ledger, cancellationToken);
                    _state.LedgerFailures.Remove(observer.ObserverId);
                    _state.LedgerCheckedUtc[observer.ObserverId] = DateTimeOffset.UtcNow;
                    _state.LedgerNextCheck[observer.ObserverId] = _pageExpiry.GetValueOrDefault(path, DateTimeOffset.UtcNow.AddHours(1));
                    await SaveStateAsync();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    _state.LedgerFailures[observer.ObserverId] = ex.GetType().Name;
                    _state.LedgerNextCheck[observer.ObserverId] = DateTimeOffset.UtcNow.AddMinutes(5);
                    LedgerWarning = "Some ledgers could not refresh; saved data retained, retry in 5 minutes or after ESI cooldown.";
                    EsiDiagnostics.Write($"Ledger {observer.ObserverId} deferred: {ex.GetType().Name}");
                    if (ex is EsiRequestException esi && (int)esi.StatusCode is 420 or 429) break;
                }
            }

            progress?.Report("Resolving miner and corporation names...");
            await ResolveLedgerNamesAsync(cancellationToken);
            progress?.Report("Updating compressed Jita ore valuations...");
            await UpdateMarketPricesAsync(cancellationToken);
            PruneHistory(DateTimeOffset.UtcNow);
            RebuildPullMinedTotals();

            EvaluateExpiredFields(DateTimeOffset.UtcNow);
            if (_state.CycleAnchorStructureId == 0) _state.CycleAnchorStructureId = MoonCycle.ChooseAnchor(_state.Pulls.Values);
            _state.SelectedCharacterId = pilot.CharacterId;
            OperatingAlerts = MoonOperatingAlert.Evaluate(structures, extractions, DateTimeOffset.UtcNow);
            _state.LastRefreshUtc = DateTimeOffset.UtcNow;
            var activeObservers = observers.Select(o => o.ObserverId).ToHashSet();
            var deadline = _pageExpiry.Where(k => !k.Key.Contains("/observers/") || k.Key.EndsWith("/mining/observers/")).Select(k => k.Value)
                .Concat(_state.LedgerNextCheck.Where(k => activeObservers.Contains(k.Key)).Select(k => k.Value)).DefaultIfEmpty(DateTimeOffset.UtcNow.AddMinutes(5)).Min();
            NextRefreshUtc = deadline > DateTimeOffset.UtcNow.AddMinutes(1) ? deadline : DateTimeOffset.UtcNow.AddMinutes(1);

            await SaveStateAsync();

            progress?.Report(
                $"Moon report updated at " +
                $"{DateTime.Now:HH:mm:ss}. {LedgerFreshness} | {PriceStatus}");
            Refreshed?.Invoke();
            return BuildSnapshot(DateTimeOffset.UtcNow);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task UpdateFuelAsync(List<EsiCorporationStructure> structures, long corporationId, EvePilotProfile pilot, string token, CancellationToken ct)
    {
        _state.Structures = structures;
        _state.FuelUpdatedUtc = DateTimeOffset.UtcNow;
        foreach (int system in structures.Select(s => s.SystemId).Where(id => id > 0).Distinct()) await GetSystemNameAsync(system, ct);
        if (!pilot.Scopes.Contains(FuelAssetsScope))
        {
            _state.FuelAssetsUpdatedUtc = null;
            _state.FuelAssets.Clear();
            _state.FuelQuantityStatus = "Expiry is available. Reauthorize the moon reader with corporation asset access for fuel quantities.";
            return;
        }
        try
        {
            var assets = await GetPagedAsync<EveAssetItem>($"/corporations/{corporationId}/assets/", token, ct);
            var fuel = assets.Where(a => a.LocationFlag == "StructureFuel").ToList();
            foreach (var type in fuel.Select(a => a.TypeId).Distinct()) await GetTypeAsync(type, ct);
            _state.FuelAssets = fuel;
            _state.FuelAssetsUpdatedUtc = DateTimeOffset.UtcNow;
            _state.FuelQuantityStatus = $"Fuel-bay quantities: {_state.FuelAssetsUpdatedUtc:dd MMM HH:mm} UTC. Alert threshold: 80 days.";
        }
        catch (EsiRequestException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            _state.FuelQuantityStatus = "ESI denied corporation asset access. Expiry remains available; quantities need an authorized reader.";
            _state.FuelAssetsUpdatedUtc = null;
            _state.FuelAssets.Clear();
        }
    }

    private StationFuelRow[] BuildFuelRows(DateTimeOffset now) => _state.Structures
        .Where(s => s.Services.Any(x => x.Name.Contains("moon", StringComparison.OrdinalIgnoreCase)))
        .Select(s => new StationFuelRow
    {
        StructureId = s.StructureId, StructureName = string.IsNullOrWhiteSpace(s.Name) ? $"Structure {s.StructureId}" : s.Name,
        SystemName = _state.SystemNames.GetValueOrDefault(s.SystemId, $"System {s.SystemId}"), TypeId = s.TypeId,
        Expires = s.FuelExpires, Now = now,
        Services = string.Join(", ", s.Services.Select(service => service.Name + " (" + service.State + ")")),
        Quantity = _state.FuelAssetsUpdatedUtc == null ? "Access needed" :
            string.Join(" | ", _state.FuelAssets.Where(a => a.LocationId == s.StructureId).GroupBy(a => a.TypeId).Select(g => $"{g.Sum(a => a.Quantity):N0} {_state.TypeNames.GetValueOrDefault(g.Key, IndustryCatalog.Name(g.Key))}")) is { Length: > 0 } quantity ? quantity : "0 recorded",
    }).OrderBy(s => s.Days ?? double.MaxValue).ThenBy(s => s.StructureName).ToArray();

    public async Task SaveProfileAsync(MoonProfile profile)
    {
        await _gate.WaitAsync();
        try
        {
            profile.ZeolitesPercent = Clamp(profile.ZeolitesPercent, 0, 100);
            profile.SylvitePercent = Clamp(profile.SylvitePercent, 0, 100);
            profile.BitumensPercent = Clamp(profile.BitumensPercent, 0, 100);
            profile.CoesitePercent = Clamp(profile.CoesitePercent, 0, 100);
            profile.ProfileConfigured = true;
            profile.FieldLifetimeHours =
                Clamp(profile.FieldLifetimeHours, 1, 168);
            profile.WastePercent = Clamp(profile.WastePercent, 0, 100);
            if (profile.MoonId == 0)
            {
                string key = NormalizeMoonName(profile.MoonName);
                if (string.IsNullOrWhiteSpace(key))
                    throw new InvalidOperationException(
                        "This pending moon needs a name before it can be saved.");
                _state.PendingProfilesByMoonName[key] = profile;
            }
            else
            {
                _state.Profiles[profile.MoonId] = profile;
            }
            await SaveStateAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ImportProfilesAsync(
        IEnumerable<MoonProfile> profiles)
    {
        await _gate.WaitAsync();
        try
        {
            foreach (MoonProfile profile in profiles.Where(p => p.MoonId != 0))
            {
                profile.ZeolitesPercent =
                    Clamp(profile.ZeolitesPercent, 0, 100);
                profile.SylvitePercent =
                    Clamp(profile.SylvitePercent, 0, 100);
                profile.BitumensPercent =
                    Clamp(profile.BitumensPercent, 0, 100);
                profile.CoesitePercent =
                    Clamp(profile.CoesitePercent, 0, 100);
                profile.ProfileConfigured = true;
                profile.FieldLifetimeHours =
                    Clamp(profile.FieldLifetimeHours, 1, 168);
                profile.WastePercent = Clamp(profile.WastePercent, 0, 100);

                if (_state.Profiles.TryGetValue(
                        profile.MoonId, out MoonProfile? existing))
                {
                    profile.StructureId = profile.StructureId > 0
                        ? profile.StructureId : existing.StructureId;
                    profile.MoonName = First(profile.MoonName, existing.MoonName);
                    profile.StructureName = First(
                        profile.StructureName, existing.StructureName);
                    profile.SystemId = profile.SystemId > 0
                        ? profile.SystemId : existing.SystemId;
                    profile.SystemName = First(
                        profile.SystemName, existing.SystemName);
                }

                _state.Profiles[profile.MoonId] = profile;
            }

            await SaveStateAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<MoonProfileImportResult> ImportProfilesByNameAsync(
        IEnumerable<MoonProfile> profiles)
    {
        // Validate BEFORE changing stored state. A failed import keeps the old mapping.
        var incoming = profiles.Select(CloneProfile).ToArray();
        if (incoming.Length == 0 || incoming.Any(p => string.IsNullOrWhiteSpace(p.MoonName)))
            throw new InvalidOperationException("CSV must contain at least one named moon and no blank moon names.");
        var keys = incoming.Select(p => NormalizeMoonName(p.MoonName)).ToArray();
        if (keys.Distinct(StringComparer.Ordinal).Count() != keys.Length)
            throw new InvalidOperationException("CSV contains duplicate moon names. Keep one row per moon.");
        await _gate.WaitAsync();
        try
        {
            // Preserve a private, local recovery copy before transitioning older state.
            // Never ship, commit or export this file automatically.
            if (!_state.MoonCsvImported && File.Exists(_stateFile))
            {
                var backupName = "moon-report-before-csv-import-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss") + ".json";
                File.Copy(_stateFile, Path.Combine(Path.GetDirectoryName(_stateFile)!, backupName), false);
            }
            // CSV replaces only private composition/nickname overrides. It never
            // deletes independently discovered ESI identities or mining history.
            var allowed = keys.ToHashSet(StringComparer.Ordinal);
            foreach (MoonProfile profile in _state.Profiles.Values)
            {
                if (allowed.Contains(NormalizeMoonName(profile.MoonName))) continue;
                profile.ProfileConfigured = false;
                profile.ZeolitesPercent = profile.SylvitePercent = 0;
                profile.BitumensPercent = profile.CoesitePercent = 0;
                if (_state.Structures.FirstOrDefault(s => s.StructureId == profile.StructureId) is { } structure)
                    profile.StructureName = structure.Name;
            }
            _state.PendingProfilesByMoonName.Clear();
            _state.ImportedMoonNames = keys.ToList();
            _state.MoonCsvImported = true;
            int matched = 0;
            foreach (var imported in incoming)
            {
                string key = NormalizeMoonName(imported.MoonName);
                MoonProfile? existing = _state.Profiles.Values.FirstOrDefault(p => NormalizeMoonName(p.MoonName) == key);
                if (existing != null)
                {
                    ApplyComposition(existing, imported);
                    if (imported.StructureId > 0) existing.StructureId = imported.StructureId;
                    matched++;
                }
                else if (imported.MoonId > 0 || imported.StructureId > 0)
                {
                    // Negative ID is a local placeholder until ESI resolves the moon.
                    imported.MoonId = imported.MoonId > 0 ? imported.MoonId : -Math.Abs(imported.StructureId);
                    imported.ProfileConfigured = true;
                    _state.Profiles[imported.MoonId] = imported;
                }
                else
                {
                    imported.MoonId = 0;
                    imported.ProfileConfigured = true;
                    _state.PendingProfilesByMoonName[key] = imported;
                }
            }
            await SaveStateAsync();
            return new MoonProfileImportResult
            {
                Total = incoming.Length, Matched = matched, Pending = incoming.Length - matched
            };
        }
        finally { _gate.Release(); }
    }
    public IReadOnlyList<MoonProfile> ExportProfiles()
    {
        if (!HasImportedMoonList) return Array.Empty<MoonProfile>();
        return _state.Profiles.Values.Where(p => Imported(p.MoonName))
            .Concat(_state.PendingProfilesByMoonName.Values)
            .OrderBy(p => p.MoonName, StringComparer.OrdinalIgnoreCase)
            .Select(CloneProfile)
            .ToArray();
    }

    // Publish all schedule membership and timing before any asynchronous name lookup.
    // The UI timer reads this state while enrichment is awaiting ESI responses.
    internal static void ApplyExtractionSchedules(MoonReportState state, IReadOnlyList<EsiMoonExtraction> extractions)
    {
        var current = extractions.Select(PullId).ToHashSet();
        foreach (MoonPullRecord previous in state.Pulls.Values)
            previous.SeenInLatestExtractionList = current.Contains(previous.Id);
        foreach (var extraction in extractions)
        {
            string id = PullId(extraction);
            if (!state.Pulls.TryGetValue(id, out var pull))
                state.Pulls[id] = pull = new MoonPullRecord { Id = id, StructureId = extraction.StructureId };
            pull.SeenInLatestExtractionList = true;
            pull.MoonId = extraction.MoonId;
            pull.ExtractionStartUtc = extraction.ExtractionStartTime;
            pull.ChunkArrivalUtc = extraction.ChunkArrivalTime;
            pull.NaturalDecayUtc = extraction.NaturalDecayTime;
            state.EsiKnownMoonIds.Add(extraction.MoonId);
            state.EsiKnownStructureIds.Add(extraction.StructureId);
        }
    }

    private async Task UpdateExtractionsAsync(
        IReadOnlyList<EsiMoonExtraction> extractions,
        IReadOnlyDictionary<long, EsiCorporationStructure> structures,
        IProgress<string>? progress,
        CancellationToken cancellationToken)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        ApplyExtractionSchedules(_state, extractions);

        int index = 0;
        foreach (EsiMoonExtraction extraction in extractions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            index++;
            progress?.Report(
                $"Resolving moon {index:N0} of {extractions.Count:N0}...");

            MoonPullRecord pull = _state.Pulls[PullId(extraction)];

            if (structures.TryGetValue(
                    extraction.StructureId,
                    out EsiCorporationStructure? structure))
            {
                pull.StructureName = structure.Name;
                pull.SystemId = structure.SystemId;
            }

            EsiMoonPublic moon = await GetPublicAsync<EsiMoonPublic>(
                $"/universe/moons/{extraction.MoonId}/",
                cancellationToken);
            pull.MoonName = First(moon.Name, $"Moon {extraction.MoonId}");
            if (pull.SystemId <= 0)
                pull.SystemId = moon.SystemId;
            pull.SystemName = await GetSystemNameAsync(
                pull.SystemId, cancellationToken);

            // ESI is the discovery authority; CSV supplies optional personal metadata.
            _state.EsiKnownMoonIds.Add(extraction.MoonId);
            _state.EsiKnownStructureIds.Add(extraction.StructureId);

            if (!_state.Profiles.TryGetValue(
                    extraction.MoonId, out MoonProfile? profile))
            {
                MoonProfile? placeholder = _state.Profiles.Values
                    .FirstOrDefault(item =>
                        item.StructureId == extraction.StructureId &&
                        item.MoonId < 0);

                profile = placeholder != null
                    ? CloneProfile(placeholder)
                    : new MoonProfile
                    {
                        MoonId = extraction.MoonId
                    };
                if (placeholder != null)
                {
                    _state.Profiles.Remove(placeholder.MoonId);
                    profile.MoonId = extraction.MoonId;
                }
                _state.Profiles[extraction.MoonId] = profile;
            }

            profile.StructureId = pull.StructureId;
            profile.MoonName = pull.MoonName;
            profile.StructureName = First(profile.StructureName, pull.StructureName);
            if (!Imported(pull.MoonName))
            {
                // Never resurrect legacy bundled composition/nicknames after
                // ESI discovers an otherwise-unconfigured moon.
                profile.ProfileConfigured = false;
                profile.ZeolitesPercent = profile.SylvitePercent = 0;
                profile.BitumensPercent = profile.CoesitePercent = 0;
                profile.StructureName = pull.StructureName;
            }
            profile.SystemId = pull.SystemId;
            profile.SystemName = pull.SystemName;

            string profileKey = NormalizeMoonName(pull.MoonName);
            if (_state.PendingProfilesByMoonName.TryGetValue(
                    profileKey, out MoonProfile? pendingProfile))
            {
                ApplyComposition(profile, pendingProfile);
                _state.PendingProfilesByMoonName.Remove(profileKey);
            }

            MoonPullRecord? previous = _state.Pulls.Values
                .Where(p =>
                    p.StructureId == pull.StructureId &&
                    p.Id != pull.Id &&
                    p.FracturedUtc == null &&
                    !p.OutcomeUnobserved)
                .OrderByDescending(p => p.ChunkArrivalUtc)
                .FirstOrDefault();

            if (previous != null &&
                extraction.ExtractionStartTime >= previous.ChunkArrivalUtc)
            {
                if (extraction.ExtractionStartTime < previous.NaturalDecayUtc)
                {
                    MarkFractured(
                        previous,
                        extraction.ExtractionStartTime,
                        ProfileFor(previous));
                }
                else
                {
                    MarkFractured(previous, previous.NaturalDecayUtc, ProfileFor(previous));
                }
            }
        }

        foreach (MoonPullRecord missing in _state.Pulls.Values.Where(p =>
                     !p.SeenInLatestExtractionList &&
                     p.FracturedUtc == null &&
                     !p.OutcomeUnobserved))
        {
            if (now >= missing.NaturalDecayUtc)
            {
                MarkFractured(missing, missing.NaturalDecayUtc, ProfileFor(missing));
            }
            else if (now >= missing.ChunkArrivalUtc)
            {
                MarkFractured(missing, now, ProfileFor(missing));
            }
        }
    }

    private async Task UpdateIdleDrillsAsync(
        IReadOnlyList<EsiCorporationStructure> structures,
        HashSet<long> activeStructureIds,
        CancellationToken cancellationToken)
    {
        foreach (EsiCorporationStructure structure in structures)
        {
            cancellationToken.ThrowIfCancellationRequested();
            bool hasMoonService = structure.Services.Any(service =>
                service.Name.Contains("moon", StringComparison.OrdinalIgnoreCase));
            if (!hasMoonService && !activeStructureIds.Contains(structure.StructureId))
                continue;

            _state.EsiKnownStructureIds.Add(structure.StructureId);
            string systemName = await GetSystemNameAsync(structure.SystemId, cancellationToken);
            MoonProfile? existing = _state.Profiles.Values.FirstOrDefault(p =>
                p.StructureId == structure.StructureId);
            if (existing != null)
            {
                existing.StructureName = First(existing.StructureName, structure.Name);
                if (!Imported(existing.MoonName))
                {
                    existing.ProfileConfigured = false;
                    existing.ZeolitesPercent = existing.SylvitePercent = 0;
                    existing.BitumensPercent = existing.CoesitePercent = 0;
                    existing.StructureName = structure.Name;
                }
                existing.SystemId = structure.SystemId;
                existing.SystemName = systemName;
                continue;
            }

            // ESI does not identify the moon of an idle drill until an extraction
            // exists. Use a clearly provisional local placeholder, not an invented moon.
            long placeholderId = -Math.Abs(structure.StructureId);
            _state.Profiles[placeholderId] = new MoonProfile
            {
                MoonId = placeholderId,
                StructureId = structure.StructureId,
                MoonName = "Moon not yet identified by ESI",
                StructureName = structure.Name,
                SystemId = structure.SystemId,
                SystemName = systemName,
                ProfileConfigured = false
            };
        }
    }

    private async Task ApplyLedgerAsync(
        long observerId,
        IReadOnlyList<EsiMiningLedgerEntry> ledger,
        CancellationToken cancellationToken)
    {
        var dailyAbsolute = new Dictionary<string, double>(
            StringComparer.OrdinalIgnoreCase);

        foreach (EsiMiningLedgerEntry entry in ledger)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string key = string.Join(
                ":",
                observerId.ToString(CultureInfo.InvariantCulture),
                entry.LastUpdated.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                entry.CharacterId.ToString(CultureInfo.InvariantCulture),
                entry.RecordedCorporationId.ToString(CultureInfo.InvariantCulture),
                entry.TypeId.ToString(CultureInfo.InvariantCulture));

            EsiTypePublic type = await GetTypeAsync(
                entry.TypeId, cancellationToken);
            string? family = OreFamily(type.Name);
            string dailyKey = string.Join(
                ":",
                observerId.ToString(CultureInfo.InvariantCulture),
                entry.LastUpdated.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
                family);
            dailyAbsolute.TryGetValue(dailyKey, out double dailyM3);
            if (family != null)
                dailyAbsolute[dailyKey] = dailyM3 + entry.Quantity * Math.Max(0, type.Volume);

            MoonPullRecord? observedPull = FindOrCreateLedgerPull(
                observerId, entry.LastUpdated);
            _state.LedgerTotals[key] = entry.Quantity;
            double price = _state.TypePrices.TryGetValue(
                entry.TypeId, out double foundPrice) ? foundPrice : 0;
            _state.LedgerHistory[key] = new MoonLedgerRecord
            {
                Key = key,
                PullId = observedPull?.Id ?? "",
                ObserverId = observerId,
                CharacterId = entry.CharacterId,
                RecordedCorporationId = entry.RecordedCorporationId,
                TypeId = entry.TypeId,
                Date = entry.LastUpdated.Date,
                Quantity = entry.Quantity,
                VolumeM3 = entry.Quantity * Math.Max(0, type.Volume),
                EstimatedIsk = entry.Quantity * Math.Max(0, price),
                OreName = type.Name,
                LastSeenUtc = DateTimeOffset.UtcNow
            };
        }

        foreach (KeyValuePair<string, double> item in dailyAbsolute)
            _state.DailyMinedM3[item.Key] = item.Value;

        _state.BaselinedObservers.Add(observerId);
    }

    private void RebuildPullMinedTotals()
    {
        foreach (MoonPullRecord pull in _state.Pulls.Values)
        {
            pull.MinedM3ByOre.Clear();
            pull.JackpotObserved = false;
        }

        foreach (MoonLedgerRecord record in _state.LedgerHistory.Values)
        {
            if (string.IsNullOrWhiteSpace(record.PullId) ||
                !_state.Pulls.TryGetValue(
                    record.PullId, out MoonPullRecord? pull))
                continue;
            pull.MinedM3ByOre.TryGetValue(
                record.OreName, out double existing);
            pull.MinedM3ByOre[record.OreName] = existing + record.VolumeM3;
            if (record.OreName.Contains(
                    "Glistening", StringComparison.OrdinalIgnoreCase))
                pull.JackpotObserved = true;
        }
    }

    private MoonPullRecord? FindLedgerPull(
        long observerId,
        DateTime ledgerDate)
    {
        DateTimeOffset dayStart = new DateTimeOffset(
            DateTime.SpecifyKind(ledgerDate.Date, DateTimeKind.Utc));
        DateTimeOffset dayEnd = dayStart.AddDays(1);
        MoonPullRecord[] candidates = _state.Pulls.Values
            .Where(p =>
                p.StructureId == observerId &&
                !p.OutcomeUnobserved)
            .OrderByDescending(p => p.FracturedUtc ?? p.ChunkArrivalUtc)
            .ToArray();

        return candidates.FirstOrDefault(p =>
            (p.FracturedUtc ?? p.ChunkArrivalUtc) < dayEnd &&
            (p.EstimatedFieldExpiryUtc ??
             p.ChunkArrivalUtc.AddHours(
                 ProfileFor(p).FieldLifetimeHours)) >= dayStart);
    }

    private MoonPullRecord? FindOrCreateLedgerPull(
        long observerId,
        DateTime ledgerDate)
    {
        MoonPullRecord? matched = FindLedgerPull(observerId, ledgerDate);
        if (matched != null)
            return matched;

        DateTimeOffset dayStart = new DateTimeOffset(
            DateTime.SpecifyKind(ledgerDate.Date, DateTimeKind.Utc));
        DateTimeOffset dayEnd = dayStart.AddDays(1);

        // ESI only exposes the extraction currently running at a refinery. If
        // the app starts after a fracture, the previous pull is absent even
        // though its ore is present in the corporation mining ledger. The new
        // extraction normally starts when that field is fractured, so use it
        // as a stable anchor and reconstruct the immediately preceding field.
        MoonPullRecord? nextExtraction = _state.Pulls.Values
            .Where(p =>
                p.StructureId == observerId &&
                p.SeenInLatestExtractionList &&
                Math.Abs((p.ExtractionStartUtc - dayStart).TotalDays) <= 7)
            .OrderBy(p => Math.Abs(
                (p.ExtractionStartUtc - dayStart).TotalHours))
            .FirstOrDefault();

        if (nextExtraction == null)
            return null;

        string inferredId = "ledger-field:" + nextExtraction.Id;
        if (_state.Pulls.TryGetValue(
                inferredId, out MoonPullRecord? inferred))
        {
            if (!inferred.EstimatedFieldExpiryUtc.HasValue ||
                inferred.EstimatedFieldExpiryUtc.Value < dayEnd)
            {
                inferred.EstimatedFieldExpiryUtc = dayEnd;
                inferred.NaturalDecayUtc = dayEnd;
                if (inferred.ExpiredUtc.HasValue &&
                    inferred.ExpiredUtc.Value < dayEnd)
                    inferred.ExpiredUtc = null;
            }
            return inferred;
        }

        MoonProfile profile = ProfileFor(nextExtraction);
        double fieldHours = profile.FieldLifetimeHours > 0
            ? profile.FieldLifetimeHours
            : 48;
        DateTimeOffset fractured = nextExtraction.ExtractionStartUtc < dayEnd
            ? nextExtraction.ExtractionStartUtc
            : dayStart;
        TimeSpan pullLength =
            nextExtraction.ChunkArrivalUtc -
            nextExtraction.ExtractionStartUtc;
        if (pullLength <= TimeSpan.Zero)
            pullLength = TimeSpan.FromDays(54);
        DateTimeOffset fieldExpiry = fractured.AddHours(fieldHours);
        if (fieldExpiry < dayEnd)
            fieldExpiry = dayEnd;

        inferred = new MoonPullRecord
        {
            Id = inferredId,
            StructureId = nextExtraction.StructureId,
            MoonId = nextExtraction.MoonId,
            MoonName = nextExtraction.MoonName,
            StructureName = nextExtraction.StructureName,
            SystemId = nextExtraction.SystemId,
            SystemName = nextExtraction.SystemName,
            ExtractionStartUtc = fractured - pullLength,
            ChunkArrivalUtc = fractured,
            NaturalDecayUtc = fieldExpiry,
            FracturedUtc = fractured,
            EstimatedFieldExpiryUtc = fieldExpiry,
            SeenInLatestExtractionList = false
        };
        _state.Pulls[inferredId] = inferred;
        return inferred;
    }

    private void RecoverFieldHistory(DateTimeOffset now)
    {
        // natural_decay_time is the automatic fracture deadline, not belt despawn.
        foreach (var pull in _state.Pulls.Values.ToArray())
        {
            if (!pull.FracturedUtc.HasValue && pull.NaturalDecayUtc > pull.ChunkArrivalUtc && now >= pull.NaturalDecayUtc)
            {
                pull.OutcomeUnobserved = false;
                pull.ExpiredUtc = null;
                MarkFractured(pull, pull.NaturalDecayUtc, ProfileFor(pull));
            }
        }
        // An extraction schedule does not prove a previous rock field existed.
        // Only mining-ledger evidence may reconstruct a previously unseen field.
    }

    private void EvaluateExpiredFields(DateTimeOffset now)
    {
        foreach (MoonPullRecord pull in _state.Pulls.Values)
        {
            if (pull.FracturedUtc.HasValue &&
                pull.EstimatedFieldExpiryUtc.HasValue &&
                !pull.ExpiredUtc.HasValue &&
                now >= pull.EstimatedFieldExpiryUtc.Value)
            {
                pull.ExpiredUtc = pull.EstimatedFieldExpiryUtc.Value;
            }
        }
    }

    private void MarkFractured(
        MoonPullRecord pull,
        DateTimeOffset fracturedUtc,
        MoonProfile profile)
    {
        pull.FracturedUtc = fracturedUtc;
        pull.EstimatedFieldExpiryUtc = fracturedUtc.AddHours(
            profile.FieldLifetimeHours > 0
                ? profile.FieldLifetimeHours
                : 48);
    }

    public IReadOnlyList<FuelAlignmentRow> PlanRefuelling(double days, DateTimeOffset now) =>
        StationFuelAlignment.Build(_state.Structures, _state.FuelAssets,
            _state.TypeNames, _state.FuelAssetsUpdatedUtc, now, now.AddDays(days));

    public IReadOnlyList<MoonAuditView> ReportFields(DateTime start, DateTime end) =>
        _state.Pulls.Values.Where(p => VisiblePull(p) &&
            ((p.FracturedUtc is { } f && f.UtcDateTime >= start && f.UtcDateTime < end) ||
             (p.ExpiredUtc is { } e && e.UtcDateTime >= start && e.UtcDateTime < end)))
        .OrderBy(p => p.FracturedUtc).Select(p => BuildAudit(p, ProfileFor(p))).ToArray();

    private MoonReportSnapshot BuildSnapshot(DateTimeOffset now)
    {
        RecoverFieldHistory(now);
        EvaluateExpiredFields(now);
        var cards = new List<MoonCardView>();
        var audit = new List<MoonAuditView>();

        foreach (MoonProfile profile in _state.Profiles.Values.Where(VisibleProfile))
        {
            MoonPullRecord? pull = SelectCardPull(profile.MoonId, now);

            cards.Add(BuildCard(profile, pull, now));
        }
        foreach (MoonProfile pending in
                     _state.PendingProfilesByMoonName.Values)
        {
            cards.Add(BuildCard(pending, null, now));
        }

        foreach (MoonPullRecord pull in _state.Pulls.Values
                     .Where(p => VisiblePull(p) && p.ExpiredUtc.HasValue)
                     .OrderByDescending(p => p.ExpiredUtc))
        {
            audit.Add(BuildAudit(pull, ProfileFor(pull)));
        }

        MoonCardView[] orderedCards = cards
            .OrderBy(c => StatusOrder(c.Status))
            .ThenBy(c => NextSortTime(c.PullId))
            .ThenBy(c => c.MoonName, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        MoonAuditView[] auditRows = audit.ToArray();
        DateTimeOffset calendarCutoff = DateTimeOffset.MinValue;
        MoonCardView[] calendarCards = _state.Pulls.Values
            .Where(pull => VisiblePull(pull) && pull.ChunkArrivalUtc >= calendarCutoff)
            .Select(pull => BuildCard(ProfileFor(pull), pull, now))
            .OrderBy(card => card.ScheduleUtc)
            .ToArray();
        MoonDailyTotalView[] daily = BuildDailyTotals();
        MoonPeriodReportView[] monthly = BuildPeriodReports(daily, true);
        MoonPeriodReportView[] weekly = BuildPeriodReports(daily, false);
        (MoonLedgerMoonView[] ledgerMoons,
            MoonLedgerPullView[] ledgerPulls) = BuildLedgerViews(now);

        MoonPullRecord[] reliableExpired = _state.Pulls.Values
            .Where(p =>
                VisiblePull(p) && p.ExpiredUtc.HasValue &&
                !p.OutcomeUnobserved &&
                ProfileFor(p).ProfileConfigured)
            .ToArray();
        double zeoLost = reliableExpired.Sum(p =>
            Remaining(p, ProfileFor(p), "zeolit"));
        double sylviteLost = reliableExpired.Sum(p =>
            Remaining(p, ProfileFor(p), "sylvit"));
        double bitumensLost = reliableExpired.Sum(p =>
            Remaining(p, ProfileFor(p), "bitumen"));
        double coesiteLost = reliableExpired.Sum(p =>
            Remaining(p, ProfileFor(p), "coesite"));

        return new MoonReportSnapshot
        {
            Cycle = MoonCycle.Build(_state, now, p => new[] { "zeolit", "sylvit", "bitumen", "coesite" }.Sum(f => ProfileFor(p).ProfileConfigured ? Remaining(p, ProfileFor(p), f) : 0), VisiblePull),
            Fuel = BuildFuelRows(now),
            FuelAlignment = StationFuelAlignment.Build(_state.Structures, _state.FuelAssets,
                _state.TypeNames, _state.FuelAssetsUpdatedUtc, now),
            FuelAlignmentTargetUtc = _state.Structures.Where(s => s.FuelExpires > now &&
                s.Services.Any(x => x.Name.Contains("moon", StringComparison.OrdinalIgnoreCase)))
                .Select(s => s.FuelExpires).Max(),
            FuelStatus = (_state.FuelUpdatedUtc is { } updated ? $"Expiry data: {updated:dd MMM HH:mm} UTC. " : "Refresh ESI to load fuel. ") + _state.FuelQuantityStatus,
            LastRefreshUtc = _state.LastRefreshUtc,
            GeneratedUtc = now,
            Cards = orderedCards,
            CalendarCards = calendarCards,
            Audit = auditRows,
            ScheduledCount = calendarCards.Count(c => c.Status == "SCHEDULED"),
            ReadyCount = calendarCards.Count(c => c.Status == "READY"),
            ActiveFieldCount = calendarCards.Count(c => c.Status == "FIELD ACTIVE"),
            InferredFieldCount = calendarCards.Count(c => c.Status == "FIELD INFERRED"),
            TargetDespawnCount =
                auditRows.Count(a => a.Outcome == "ORE LEFT"),
            ZeolitesLostM3 = zeoLost,
            SylviteLostM3 = sylviteLost,
            BitumensLostM3 = bitumensLost,
            CoesiteLostM3 = coesiteLost,
            TotalMinedM3 = daily.Sum(d => d.TotalM3),
            TotalLostM3 = zeoLost + sylviteLost + bitumensLost + coesiteLost,
            ZeolitesMinedM3 = daily.Sum(d => d.ZeolitesM3),
            SylviteMinedM3 = daily.Sum(d => d.SylviteM3),
            BitumensMinedM3 = daily.Sum(d => d.BitumensM3),
            CoesiteMinedM3 = daily.Sum(d => d.CoesiteM3),
            JackpotCount = _state.Pulls.Values.Count(p => p.JackpotObserved),
            DailyTotals = daily,
            MonthlyReports = monthly,
            WeeklyReports = weekly,
            LedgerMoons = ledgerMoons,
            LedgerPulls = ledgerPulls
        };
    }

    private string StructureIcon(long id)
    {
        int type = _state.Structures.FirstOrDefault(s => s.StructureId == id)?.TypeId ?? 0;
        return type > 0 ? $"https://images.evetech.net/types/{type}/icon?size=32" : "";
    }

    private MoonCardView BuildCard(
        MoonProfile profile,
        MoonPullRecord? pull,
        DateTimeOffset now)
    {
        if (pull == null)
        {
            return new MoonCardView
            {
                StructureImageUri = StructureIcon(profile.StructureId),
                MoonId = profile.MoonId,
                StructureId = profile.StructureId,
                MoonName = Imported(profile.MoonName)
                    ? First(profile.StructureName, profile.MoonName)
                    : First(profile.MoonName, $"Moon {profile.MoonId}"),
                StructureName = profile.StructureName,
                SystemName = profile.SystemName,
                Status = "IDLE",
                StatusBrush = "#607D8B",
                ScheduleLabel = "NEXT PULL",
                ScheduleValue = "No active extraction",
                LastFracture = InferredLastFracture(profile.StructureId),
                HasTargetProfile = HasTargetProfile(profile),
                OreSummary = ProfileOreSummary(profile),
                OreRows = BuildOreRows(profile, null),
                Profile = CloneProfile(profile)
            };
        }

        string status;
        string brush;
        string label;
        string value;

        if (!pull.FracturedUtc.HasValue && pull.SeenInLatestExtractionList && now < pull.ChunkArrivalUtc)
        {
            status = "SCHEDULED";
            brush = "#46C7C7";
            label = "FRACTURES";
            value = DateAndRelative(pull.ChunkArrivalUtc, now);
        }
        else if (!pull.FracturedUtc.HasValue && pull.SeenInLatestExtractionList)
        {
            status = "READY";
            brush = "#FFB74D";
            label = "READY SINCE";
            value = DateAndRelative(pull.ChunkArrivalUtc, now);
        }
        else if (pull.FracturedUtc.HasValue && !pull.ExpiredUtc.HasValue)
        {
            // ESI has no 'field exists' endpoint. Only recent mining supports an
            // observed field label; all other field estimates remain unconfirmed.
            bool observed = RecentlyMined(pull, now);
            status = observed ? "FIELD ACTIVE" : "FIELD INFERRED";
            brush = observed ? "#81C784" : "#90A4AE";
            label = "EST. FIELD EXPIRES";
            value = pull.EstimatedFieldExpiryUtc.HasValue
                ? DateAndRelative(pull.EstimatedFieldExpiryUtc.Value, now)
                : "Unknown";
        }
        else if (pull.OutcomeUnobserved)
        {
            status = "OUTCOME UNKNOWN";
            brush = "#8D6E63";
            label = "LAST OBSERVED";
            value = pull.ExpiredUtc.HasValue
                ? DateAndRelative(pull.ExpiredUtc.Value, now)
                : "Detected";
        }
        else
        {
            status = "IDLE";
            brush = "#607D8B";
            label = "LAST FIELD";
            value = pull.ExpiredUtc.HasValue
                ? DateAndRelative(pull.ExpiredUtc.Value, now)
                : "No active extraction";
        }

        double zeoMined = Mined(pull, "zeolit");
        double sylviteMined = Mined(pull, "sylvit");
        double bitumensMined = Mined(pull, "bitumen");
        double coesiteMined = Mined(pull, "coesite");
        double zeoRemaining = Remaining(pull, profile, "zeolit");
        double sylviteRemaining = Remaining(pull, profile, "sylvit");
        double bitumensRemaining = Remaining(pull, profile, "bitumen");
        double coesiteRemaining = Remaining(pull, profile, "coesite");
        double minedTotal = zeoMined + sylviteMined +
            bitumensMined + coesiteMined;
        double remainingTotal = zeoRemaining + sylviteRemaining +
            bitumensRemaining + coesiteRemaining;
        double hours = Math.Max(0,
            (pull.ChunkArrivalUtc - pull.ExtractionStartUtc).TotalHours);
        double profileTotal = profile.ZeolitesPercent +
            profile.SylvitePercent + profile.BitumensPercent +
            profile.CoesitePercent;
        double initialTotal = hours * PullM3PerHour *
            profileTotal / 100.0;
        bool targetProfile = HasTargetProfile(profile);
        bool targetLeft = pull.ExpiredUtc.HasValue &&
            !pull.OutcomeUnobserved && targetProfile &&
            (zeoRemaining >= AlertFloorM3 ||
             sylviteRemaining >= AlertFloorM3 ||
             bitumensRemaining >= AlertFloorM3 ||
             coesiteRemaining >= AlertFloorM3);

        return new MoonCardView
        {
            StructureImageUri = StructureIcon(profile.StructureId),
            PullId = pull.Id,
            Evidence = pull.Id.StartsWith("ledger-field:") ? "Inferred from extraction restart / ledger" : "Estimated fracture from extraction history | estimated field lifetime",
            MoonId = pull.MoonId,
            StructureId = pull.StructureId,
            MoonName = Imported(profile.MoonName) ? First(profile.StructureName, profile.MoonName)
                : First(pull.MoonName, profile.MoonName),
            StructureName = First(pull.StructureName, profile.StructureName),
            SystemName = First(pull.SystemName, profile.SystemName),
            Status = targetLeft ? "TARGET LEFT" : status,
            StatusBrush = targetLeft ? "#EF5350" : brush,
            ScheduleLabel = label,
            ScheduleValue = value,
            PullLength = FormatDuration(
                pull.ChunkArrivalUtc - pull.ExtractionStartUtc),
            LastFracture = pull.FracturedUtc.HasValue
                ? DateAndRelative(pull.FracturedUtc.Value, now)
                : InferredLastFracture(pull.StructureId),
            FieldExpiry = pull.EstimatedFieldExpiryUtc.HasValue
                ? DateAndRelative(pull.EstimatedFieldExpiryUtc.Value, now)
                : "-",
            ZeolitesMined = FormatM3(zeoMined),
            ZeolitesRemaining = targetProfile
                ? FormatM3(zeoRemaining)
                : "Profile needed",
            BitumensMined = FormatM3(bitumensMined),
            BitumensRemaining = targetProfile
                ? FormatM3(bitumensRemaining)
                : "Profile needed",
            SylviteMined = FormatM3(sylviteMined),
            SylviteRemaining = targetProfile
                ? FormatM3(sylviteRemaining)
                : "Profile needed",
            CoesiteMined = FormatM3(coesiteMined),
            CoesiteRemaining = targetProfile
                ? FormatM3(coesiteRemaining)
                : "Profile needed",
            ZeolitesRemainingM3 = zeoRemaining,
            BitumensRemainingM3 = bitumensRemaining,
            SylviteRemainingM3 = sylviteRemaining,
            CoesiteRemainingM3 = coesiteRemaining,
            InitialTotalM3 = initialTotal,
            MinedTotalM3 = minedTotal,
            RemainingTotalM3 = remainingTotal,
            RemainingPercent = initialTotal > 0
                ? Math.Clamp(remainingTotal / initialTotal * 100.0, 0, 100)
                : 0,
            OreSummary = ProfileOreSummary(profile),
            RemainingSummary = targetProfile
                ? FormatM3(remainingTotal) + " est. left"
                : "Ore profile needed",
            OreRows = BuildOreRows(profile, pull),
            ScheduleUtc = pull.ChunkArrivalUtc,
            IsJackpot = pull.JackpotObserved,
            JackpotLabel = pull.JackpotObserved ? "JACKPOT OBSERVED" : "",
            HasTargetProfile = targetProfile,
            HasTargetLeftover = targetLeft,
            Profile = CloneProfile(profile)
        };
    }

    private MoonPullRecord? SelectCardPull(
        long moonId,
        DateTimeOffset now)
    {
        MoonPullRecord[] pulls = _state.Pulls.Values
            .Where(p => p.MoonId == moonId)
            .ToArray();

        // A refinery can have a newly scheduled extraction while the field
        // from its previous pull is still in space. Prefer that live field for
        // the moon card so ACTIVE, mined volume and jackpot state stay visible.
        return pulls
                   .Where(p =>
                       p.FracturedUtc.HasValue &&
                       !p.ExpiredUtc.HasValue &&
                       (!p.EstimatedFieldExpiryUtc.HasValue ||
                        now < p.EstimatedFieldExpiryUtc.Value))
                   .OrderByDescending(p => p.FracturedUtc)
                   .FirstOrDefault() ??
               pulls.OrderByDescending(p => p.ExtractionStartUtc)
                   .FirstOrDefault();
    }

    private (MoonLedgerMoonView[] Moons, MoonLedgerPullView[] Pulls)
        BuildLedgerViews(DateTimeOffset now)
    {
        DateTime cutoff = DateTime.MinValue;
        MoonLedgerPullView[] pulls = _state.Pulls.Values
            .Where(pull =>
                pull.ChunkArrivalUtc.UtcDateTime >= cutoff &&
                pull.ChunkArrivalUtc <= now)
            .OrderByDescending(pull => pull.FracturedUtc ?? pull.ChunkArrivalUtc)
            .Select(pull =>
            {
                MoonLedgerRowView[] rows = _state.LedgerHistory.Values
                    .Where(record => record.PullId == pull.Id)
                    .GroupBy(record => new
                    {
                        record.CharacterId,
                        record.RecordedCorporationId
                    })
                    .Select(group =>
                    {
                        double zeo = group.Where(record =>
                            OreFamily(record.OreName) == "zeolites")
                            .Sum(record => record.VolumeM3);
                        double syl = group.Where(record =>
                            OreFamily(record.OreName) == "sylvite")
                            .Sum(record => record.VolumeM3);
                        double bit = group.Where(record =>
                            OreFamily(record.OreName) == "bitumens")
                            .Sum(record => record.VolumeM3);
                        double coe = group.Where(record =>
                            OreFamily(record.OreName) == "coesite")
                            .Sum(record => record.VolumeM3);
                        double volume = group.Sum(record => record.VolumeM3);
                        return new MoonLedgerRowView
                        {
                            CharacterId = group.Key.CharacterId,
                            CorporationName = _state.CorporationNames.TryGetValue(
                                group.Key.RecordedCorporationId, out string? corp)
                                ? corp
                                : "Corporation name unavailable",
                            CharacterName = _state.CharacterNames.TryGetValue(
                                group.Key.CharacterId, out string? character)
                                ? character
                                : $"Character {group.Key.CharacterId}",
                            Quantity = group.Sum(record => record.Quantity),
                            VolumeM3 = volume,
                            EstimatedIsk = group.Sum(record => record.EstimatedIsk),
                            ZeolitesM3 = zeo,
                            SylviteM3 = syl,
                            BitumensM3 = bit,
                            CoesiteM3 = coe,
                            QuantityText = FormatCompact(
                                group.Sum(record => record.Quantity)),
                            VolumeText = FormatM3(volume),
                            IskText = FormatIsk(
                                group.Sum(record => record.EstimatedIsk)),
                            OreBreakdown = OreBreakdown(zeo, syl, bit, coe)
                        };
                    })
                    .OrderByDescending(row => row.VolumeM3)
                    .ToArray();
                DateTimeOffset fracture =
                    pull.FracturedUtc ?? pull.ChunkArrivalUtc;
                return new MoonLedgerPullView
                {
                    PullId = pull.Id,
                    MoonId = pull.MoonId,
                    MoonName = pull.MoonName,
                    StructureName = pull.StructureName,
                    Label = fracture.ToLocalTime().ToString("dd MMM yyyy HH:mm") +
                        (pull.JackpotObserved ? "  |  â˜… JACKPOT" : ""),
                    FractureUtc = fracture,
                    JackpotObserved = pull.JackpotObserved,
                    TotalM3 = rows.Sum(row => row.VolumeM3),
                    TotalIsk = rows.Sum(row => row.EstimatedIsk),
                    Rows = rows
                };
            })
            .ToArray();

        IEnumerable<MoonProfile> pullProfiles = _state.Pulls.Values.Where(p => Imported(p.MoonName)).Select(
            pull => new MoonProfile
            {
                MoonId = pull.MoonId,
                MoonName = pull.MoonName,
                StructureName = pull.StructureName
            });
        MoonLedgerMoonView[] moons = _state.Profiles.Values
            .Concat(_state.PendingProfilesByMoonName.Values)
            .Concat(pullProfiles)
            .Where(profile => Imported(profile.MoonName) && !profile.MoonName.Equals(
                "Moon pending ESI", StringComparison.OrdinalIgnoreCase))
            .GroupBy(profile => NormalizeMoonName(profile.MoonName))
            .Select(group => group.First())
            .Select(profile => new MoonLedgerMoonView
            {
                MoonId = profile.MoonId > 0 ? profile.MoonId : 0,
                MoonName = profile.MoonName,
                StructureName = profile.StructureName,
                Label = profile.MoonName + "  |  " + profile.StructureName
            })
            .OrderBy(moon => moon.MoonName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return (moons, pulls);
    }

    private MoonAuditView BuildAudit(
        MoonPullRecord pull,
        MoonProfile profile)
    {
        double zeoLeft = Remaining(pull, profile, "zeolit");
        double sylviteLeft = Remaining(pull, profile, "sylvit");
        double bitumensLeft = Remaining(pull, profile, "bitumen");
        double coesiteLeft = Remaining(pull, profile, "coesite");
        bool configured = HasTargetProfile(profile);
        bool reliable = configured && !pull.OutcomeUnobserved;
        bool targetLeft = reliable &&
            (zeoLeft >= AlertFloorM3 ||
             sylviteLeft >= AlertFloorM3 ||
             bitumensLeft >= AlertFloorM3 ||
             coesiteLeft >= AlertFloorM3);

        string outcome = pull.OutcomeUnobserved
            ? "UNOBSERVED"
            : !configured
                ? "PROFILE NEEDED"
                : targetLeft
                    ? "ORE LEFT"
                    : "CLEARED";

        return new MoonAuditView
        {
            OreRows = BuildOreRows(profile, pull),
            ExpiredUtc = pull.ExpiredUtc,
            FracturedUtc = pull.FracturedUtc,
            Reliable = reliable,
            TotalMined = FormatM3(Mined(pull, "zeolit") + Mined(pull, "sylvit") + Mined(pull, "bitumen") + Mined(pull, "coesite")),
            TotalLeft = reliable ? FormatM3(zeoLeft + sylviteLeft + bitumensLeft + coesiteLeft) : "Unknown",

            MoonName = Imported(profile.MoonName) ? First(profile.StructureName, profile.MoonName)
                : First(pull.MoonName, profile.MoonName),
            StructureName = First(pull.StructureName, profile.StructureName),
            SystemName = First(pull.SystemName, profile.SystemName),
            Fractured = pull.FracturedUtc?.ToLocalTime()
                .ToString("dd MMM yyyy HH:mm") ?? "-",
            Expired = pull.ExpiredUtc?.ToLocalTime()
                .ToString("dd MMM yyyy HH:mm") ?? "-",
            ZeolitesMined = FormatM3(Mined(pull, "zeolit")),
            ZeolitesLeft = reliable ? FormatM3(zeoLeft) : "Unknown",
            BitumensMined = FormatM3(Mined(pull, "bitumen")),
            BitumensLeft = reliable ? FormatM3(bitumensLeft) : "Unknown",
            SylviteMined = FormatM3(Mined(pull, "sylvit")),
            SylviteLeft = reliable ? FormatM3(sylviteLeft) : "Unknown",
            CoesiteMined = FormatM3(Mined(pull, "coesite")),
            CoesiteLeft = reliable ? FormatM3(coesiteLeft) : "Unknown",
            Outcome = outcome,
            OutcomeBrush = targetLeft
                ? "#EF5350"
                : outcome == "CLEARED"
                    ? "#81C784"
                    : "#90A4AE"
        };
    }

    private double Remaining(
        MoonPullRecord pull,
        MoonProfile profile,
        string family)
    {
        double percentage = family switch
        {
            "zeolit" => profile.ZeolitesPercent,
            "sylvit" => profile.SylvitePercent,
            "bitumen" => profile.BitumensPercent,
            "coesite" => profile.CoesitePercent,
            _ => 0
        };
        if (percentage <= 0)
            return 0;

        double hours = Math.Max(
            0,
            (pull.ChunkArrivalUtc - pull.ExtractionStartUtc).TotalHours);
        double estimatedInitial =
            hours * PullM3PerHour * percentage / 100.0;
        double removed = Mined(pull, family) *
            (1.0 + Math.Max(0, profile.WastePercent) / 100.0);
        return Math.Max(0, estimatedInitial - removed);
    }

    private static double Mined(MoonPullRecord pull, string family)
    {
        return pull.MinedM3ByOre
            .Where(pair => pair.Key.Contains(
                family, StringComparison.OrdinalIgnoreCase))
            .Sum(pair => pair.Value);
    }

    private static string? OreFamily(string name)
    {
        if (name.Contains("zeolit", StringComparison.OrdinalIgnoreCase))
            return "zeolites";
        if (name.Contains("sylvit", StringComparison.OrdinalIgnoreCase))
            return "sylvite";
        if (name.Contains("bitumen", StringComparison.OrdinalIgnoreCase))
            return "bitumens";
        if (name.Contains("coesite", StringComparison.OrdinalIgnoreCase))
            return "coesite";
        return null;
    }

    private static bool HasTargetProfile(MoonProfile profile)
    {
        return profile.ProfileConfigured;
    }

    private MoonDailyTotalView[] BuildDailyTotals()
    {
        var totals = new Dictionary<DateTime, double[]>();
        foreach (KeyValuePair<string, double> item in _state.DailyMinedM3)
        {
            string[] parts = item.Key.Split(':');
            if (parts.Length != 3 ||
                !DateTime.TryParseExact(
                    parts[1], "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out DateTime date))
                continue;

            if (!totals.TryGetValue(date.Date, out double[]? ores))
            {
                ores = new double[4];
                totals[date.Date] = ores;
            }

            switch (parts[2].ToLowerInvariant())
            {
                case "zeolites": ores[0] += item.Value; break;
                case "sylvite": ores[1] += item.Value; break;
                case "bitumens": ores[2] += item.Value; break;
                case "coesite": ores[3] += item.Value; break;
            }
        }

        DateTime[] dates = totals.Keys
            .Concat(_state.Pulls.Values.Select(
                p => p.ChunkArrivalUtc.UtcDateTime.Date))
            .Concat(_state.Pulls.Values
                .Where(p => p.ExpiredUtc.HasValue)
                .Select(p => p.ExpiredUtc!.Value.UtcDateTime.Date))
            .Distinct()
            .OrderBy(date => date)
            .ToArray();

        return dates
            .Select(date =>
            {
                double[] ores = totals.TryGetValue(date, out double[]? found)
                    ? found : new double[4];
                MoonPullRecord[] pulls = _state.Pulls.Values
                    .Where(p => p.ChunkArrivalUtc.UtcDateTime.Date == date)
                    .ToArray();
                MoonPullRecord[] expired = _state.Pulls.Values
                    .Where(p =>
                        p.ExpiredUtc?.UtcDateTime.Date == date &&
                        !p.OutcomeUnobserved &&
                        ProfileFor(p).ProfileConfigured)
                    .ToArray();
                double lost = expired.Sum(p =>
                    Remaining(p, ProfileFor(p), "zeolit") +
                    Remaining(p, ProfileFor(p), "sylvit") +
                    Remaining(p, ProfileFor(p), "bitumen") +
                    Remaining(p, ProfileFor(p), "coesite"));
                return new MoonDailyTotalView
                {
                    Date = date,
                    DateKey = date.ToString("yyyy-MM-dd"),
                    ZeolitesM3 = ores[0],
                    SylviteM3 = ores[1],
                    BitumensM3 = ores[2],
                    CoesiteM3 = ores[3],
                    LostM3 = lost,
                    PullCount = pulls.Length,
                    JackpotCount = pulls.Count(p => p.JackpotObserved)
                };
            })
            .ToArray();
    }

    private MoonPeriodReportView[] BuildPeriodReports(
        IReadOnlyList<MoonDailyTotalView> daily,
        bool monthly)
    {
        DateTime PeriodStart(DateTime date)
        {
            if (monthly)
                return new DateTime(date.Year, date.Month, 1);
            int offset = ((int)date.DayOfWeek + 6) % 7;
            return date.Date.AddDays(-offset);
        }

        var starts = daily
            .Where(d => d.TotalM3 > 0 || d.LostM3 > 0)
            .Select(d => PeriodStart(d.Date))
            .Concat(_state.Pulls.Values.Where(p => VisiblePull(p) && p.FracturedUtc.HasValue)
                .Select(p => PeriodStart(p.FracturedUtc!.Value.UtcDateTime)))
            .Concat(_state.Pulls.Values
                .Where(p => p.ExpiredUtc.HasValue)
                .Select(p => PeriodStart(p.ExpiredUtc!.Value.UtcDateTime)))
            .Distinct()
            .OrderByDescending(date => date)
            .ToArray();

        var result = new List<MoonPeriodReportView>();
        foreach (DateTime start in starts)
        {
            DateTime end = monthly
                ? start.AddMonths(1)
                : start.AddDays(7);
            MoonDailyTotalView[] rows = daily
                .Where(d => d.Date >= start && d.Date < end)
                .ToArray();
            MoonPullRecord[] pulls = _state.Pulls.Values
                .Where(p =>
                    p.ChunkArrivalUtc.UtcDateTime.Date >= start &&
                    p.ChunkArrivalUtc.UtcDateTime.Date < end &&
                    p.ChunkArrivalUtc <= DateTimeOffset.UtcNow)
                .ToArray();
            MoonPullRecord[] expired = _state.Pulls.Values
                .Where(p =>
                    p.ExpiredUtc.HasValue &&
                    p.ExpiredUtc.Value.UtcDateTime.Date >= start &&
                    p.ExpiredUtc.Value.UtcDateTime.Date < end &&
                    !p.OutcomeUnobserved &&
                    ProfileFor(p).ProfileConfigured)
                .ToArray();

            double lost = expired.Sum(p =>
                Remaining(p, ProfileFor(p), "zeolit") +
                Remaining(p, ProfileFor(p), "sylvit") +
                Remaining(p, ProfileFor(p), "bitumen") +
                Remaining(p, ProfileFor(p), "coesite"));
            double mined = rows.Sum(d => d.TotalM3);
            double efficiency = mined + lost > 0
                ? mined / (mined + lost) * 100.0
                : 0;
            DateTime inclusiveEnd = end.AddDays(-1);
            result.Add(new MoonPeriodReportView
            {
                Fields = ReportFields(start, end),
                PeriodKey = monthly
                    ? start.ToString("yyyy-MM")
                    : start.ToString("yyyy-MM-dd"),
                Label = monthly
                    ? start.ToString("MMMM yyyy")
                    : start.ToString("dd MMM") + " - " +
                      inclusiveEnd.ToString("dd MMM yyyy"),
                StartDate = start,
                EndDate = inclusiveEnd,
                MinedM3 = mined,
                LostM3 = lost,
                ZeolitesM3 = rows.Sum(d => d.ZeolitesM3),
                SylviteM3 = rows.Sum(d => d.SylviteM3),
                BitumensM3 = rows.Sum(d => d.BitumensM3),
                CoesiteM3 = rows.Sum(d => d.CoesiteM3),
                PullCount = pulls.Length,
                JackpotCount = pulls.Count(p => p.JackpotObserved),
                MinedText = FormatM3(mined),
                LostText = FormatM3(lost),
                EfficiencyText = efficiency.ToString("0.0") + "%"
            });
        }

        return result.ToArray();
    }

    private string InferredLastFracture(long structureId)
    {
        string prefix = structureId.ToString(CultureInfo.InvariantCulture) + ":";
        DateTime[] dates = _state.DailyMinedM3.Keys
            .Where(key => key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(key => key.Split(':'))
            .Where(parts => parts.Length == 3)
            .Select(parts => DateTime.TryParseExact(
                    parts[1], "yyyyMMdd", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out DateTime parsed)
                ? parsed.Date
                : DateTime.MinValue)
            .Where(date => date != DateTime.MinValue)
            .Distinct()
            .OrderBy(date => date)
            .ToArray();
        if (dates.Length == 0)
            return "Not observed yet";

        DateTime start = dates[^1];
        for (int i = dates.Length - 2; i >= 0; i--)
        {
            if ((start - dates[i]).TotalDays > 1)
                break;
            start = dates[i];
        }
        return "~ " + start.ToString("dd MMM yyyy") +
            " | ledger";
    }

    private MoonProfile ProfileFor(MoonPullRecord pull)
    {
        return _state.Profiles.TryGetValue(
            pull.MoonId, out MoonProfile? profile)
            ? profile
            : new MoonProfile
            {
                MoonId = pull.MoonId,
                StructureId = pull.StructureId,
                MoonName = pull.MoonName,
                StructureName = pull.StructureName,
                SystemId = pull.SystemId,
                SystemName = pull.SystemName
            };
    }

    public const string CompressedPriceBasis = "Jita 4-4 compressed best buy / raw unit v1";
    public string PriceStatus => "Jita 4-4 compressed buy; current-value estimates, before fees. " +
        (_state.PriceChecked.Count == 0 ? "Prices pending." : "Oldest quote: " + _state.PriceChecked.Values.Min().ToLocalTime().ToString("dd MMM HH:mm")) +
        (_state.LedgerHistory.Values.Any(r => !_state.TypePrices.ContainsKey(r.TypeId)) ? " Some ore prices unavailable; totals are partial." : "");
    public static void RevalueLedger(MoonReportState state)
    {
        foreach (var row in state.LedgerHistory.Values)
            row.EstimatedIsk = row.Quantity * Math.Max(0, state.TypePrices.GetValueOrDefault(row.TypeId));
    }
    private async Task UpdateMarketPricesAsync(CancellationToken cancellationToken)
    {
        var ids = new[] { 45490, 45491, 45492, 45493 }.Concat(_state.LedgerHistory.Values.Select(r => r.TypeId)).Distinct();
        foreach (int id in ids)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_state.PriceChecked.GetValueOrDefault(id) > DateTimeOffset.UtcNow.AddHours(-1)) continue;
            try
            {
                var type = await GetTypeAsync(id, cancellationToken);
                var quote = await _market.EnsureQuoteAsync(type.Name, cancellationToken);
                if (quote is { UsesCompressedMarket: true, JitaBestBuy: > 0 } && string.IsNullOrEmpty(quote.Error))
                {
                    _state.TypePrices[id] = quote.JitaBestBuy.Value;
                    _state.PriceChecked[id] = new DateTimeOffset(quote.FetchedAtUtc, TimeSpan.Zero);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex) { EsiDiagnostics.Write("Moon compressed quote deferred: " + ex.GetType().Name); }
        }
        RevalueLedger(_state);
    }

    private async Task ResolveLedgerNamesAsync(
        CancellationToken cancellationToken)
    {
        long[] ids = _state.LedgerHistory.Values
            .SelectMany(record => new[]
            {
                record.CharacterId,
                record.RecordedCorporationId
            })
            .Where(id => id > 0 &&
                !_state.CharacterNames.ContainsKey(id) &&
                !_state.CorporationNames.ContainsKey(id))
            .Distinct()
            .ToArray();

        foreach (long[] chunk in ids.Chunk(900))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                List<EsiUniverseNameEntry> names =
                    await PostPublicAsync<List<EsiUniverseNameEntry>>(
                        "/universe/names/", chunk, cancellationToken);
                foreach (EsiUniverseNameEntry item in names)
                {
                    if (item.Category.Equals(
                            "character", StringComparison.OrdinalIgnoreCase))
                        _state.CharacterNames[item.Id] = item.Name;
                    else if (item.Category.Equals(
                                 "corporation", StringComparison.OrdinalIgnoreCase))
                        _state.CorporationNames[item.Id] = item.Name;
                }
            }
            catch (Exception)
            {
                // IDs remain visible as fallbacks and can resolve next refresh.
            }
        }
    }

    private void PruneHistory(DateTimeOffset now)
    {
        // Intentionally empty. A 365-day sweep used to permanently delete
        // moon pulls, mined volumes and ESI ledger observations. Never do that.
    }


    private static bool IsKeyOlderThan(string key, DateTime cutoff)
    {
        string[] parts = key.Split(':');
        return parts.Length > 1 && DateTime.TryParseExact(
            parts[1], "yyyyMMdd", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out DateTime date) && date < cutoff;
    }

    private async Task<EsiTypePublic> GetTypeAsync(
        int typeId,
        CancellationToken cancellationToken)
    {
        if (_state.TypeNames.TryGetValue(typeId, out string? name) &&
            _state.TypeVolumes.TryGetValue(typeId, out double volume))
        {
            return new EsiTypePublic { Name = name, Volume = volume };
        }

        EsiTypePublic type = await GetPublicAsync<EsiTypePublic>(
            $"/universe/types/{typeId}/", cancellationToken);
        _state.TypeNames[typeId] = type.Name;
        _state.TypeVolumes[typeId] = type.Volume;
        return type;
    }

    private async Task<string> GetSystemNameAsync(
        int systemId,
        CancellationToken cancellationToken)
    {
        if (systemId <= 0)
            return "Unknown system";
        if (_state.SystemNames.TryGetValue(systemId, out string? cached))
            return cached;

        EsiUniverseName system = await GetPublicAsync<EsiUniverseName>(
            $"/universe/systems/{systemId}/", cancellationToken);
        _state.SystemNames[systemId] = system.Name;
        return system.Name;
    }

    private async Task<T> GetPublicAsync<T>(
        string path,
        CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await _http.GetAsync(
            EsiBase + path, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(
            cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new EsiRequestException(
                response.StatusCode,
                $"ESI {path} failed: {(int)response.StatusCode} " +
                response.ReasonPhrase);
        return JsonSerializer.Deserialize<T>(body, _json)
            ?? throw new InvalidOperationException(
                $"ESI returned an empty response for {path}.");
    }

    private async Task<T> PostPublicAsync<T>(
        string path,
        object bodyValue,
        CancellationToken cancellationToken)
    {
        using var content = new StringContent(
            JsonSerializer.Serialize(bodyValue, _json),
            Encoding.UTF8,
            "application/json");
        using HttpResponseMessage response = await _http.PostAsync(
            EsiBase + path, content, cancellationToken);
        string body = await response.Content.ReadAsStringAsync(
            cancellationToken);
        if (!response.IsSuccessStatusCode)
            throw new EsiRequestException(
                response.StatusCode,
                $"ESI {path} failed: {(int)response.StatusCode} " +
                response.ReasonPhrase);
        return JsonSerializer.Deserialize<T>(body, _json)
            ?? throw new InvalidOperationException(
                $"ESI returned an empty response for {path}.");
    }

    private async Task<List<T>> GetPagedAsync<T>(
        string path,
        string accessToken,
        CancellationToken cancellationToken)
    {
        var result = new List<T>();
        int page = 1;
        int pages = 1;
        DateTimeOffset? earliest = null;

        do
        {
            string separator = path.Contains('?') ? "&" : "?";
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                EsiBase + path + separator + "page=" + page);
            request.Headers.Authorization =
                new AuthenticationHeaderValue("Bearer", accessToken);

            using HttpResponseMessage response = await _http.SendAsync(
                request, cancellationToken);
            string body = await response.Content.ReadAsStringAsync(
                cancellationToken);

            if (!response.IsSuccessStatusCode)
                throw new EsiRequestException(
                    response.StatusCode,
                    $"ESI {path} failed: {(int)response.StatusCode} " +
                    response.ReasonPhrase + ". " + TrimBody(body));

            var freshAt = response.Content.Headers.Expires ?? DateTimeOffset.UtcNow.Add(response.Headers.CacheControl?.MaxAge - (response.Headers.Age ?? TimeSpan.Zero) ?? TimeSpan.FromMinutes(30));
            earliest = earliest == null || freshAt < earliest ? freshAt : earliest;
            List<T> items =
                JsonSerializer.Deserialize<List<T>>(body, _json) ?? new();
            result.AddRange(items);

            if (page == 1 &&
                response.Headers.TryGetValues("X-Pages", out var values) &&
                int.TryParse(values.FirstOrDefault(), out int parsed))
            {
                pages = Math.Max(1, parsed);
            }

            page++;
        }
        while (page <= pages);

        _pageExpiry[path] = earliest ?? DateTimeOffset.UtcNow.AddMinutes(30);
        return result;
    }

    private MoonReportState LoadState()
    {
        if (!File.Exists(_stateFile))
            return new MoonReportState();
        try
        {
            string json = File.ReadAllText(_stateFile);
            return JsonSerializer.Deserialize<MoonReportState>(json, _json)
                ?? new MoonReportState();
        }
        catch
        {
            return new MoonReportState();
        }
    }

    private void NormalizeState()
    {
        // Keep older V0.4-V0.6 state files forward-compatible. JSON can contain
        // explicit nulls even though the model properties have initializers.
        _state.ImportedMoonNames ??= new();
        _state.EsiKnownMoonIds ??= new();
        _state.EsiKnownStructureIds ??= new();
        _state.Profiles ??= new();
        _state.PendingProfilesByMoonName ??=
            new(StringComparer.OrdinalIgnoreCase);
        _state.Pulls ??= new();
        _state.Structures ??= new();
        _state.FuelAssets ??= new();
        if (_state.CycleAnchorStructureId == 0) _state.CycleAnchorStructureId = MoonCycle.ChooseAnchor(_state.Pulls.Values);
        _state.LedgerTotals ??= new();
        _state.LedgerHistory ??= new(StringComparer.OrdinalIgnoreCase);
        _state.DailyMinedM3 ??= new();
        _state.BaselinedObservers ??= new();
        _state.TypeNames ??= new();
        _state.TypeVolumes ??= new();
        _state.SystemNames ??= new();
        _state.CharacterNames ??= new();
        _state.CorporationNames ??= new();
        _state.TypePrices ??= new();
        _state.PriceChecked ??= new();
        if (_state.PriceBasis != CompressedPriceBasis)
        {
            _state.TypePrices.Clear(); _state.PriceChecked.Clear();
            _state.PriceBasis = CompressedPriceBasis;
            RevalueLedger(_state);
        }
        foreach (MoonPullRecord pull in _state.Pulls.Values)
            pull.MinedM3ByOre ??= new(StringComparer.OrdinalIgnoreCase);
    }

    // The private moon catalogue lives ONLY in the user's CSV and local state.
    public bool HasImportedMoonList => _state.MoonCsvImported && _state.ImportedMoonNames.Count > 0;
    internal static string NormalizeImportedMoon(string? value) => NormalizeMoonName(value);
    private bool Imported(string? moonName) => HasImportedMoonList &&
        _state.ImportedMoonNames.Contains(NormalizeMoonName(moonName), StringComparer.Ordinal);
    private bool VisibleProfile(MoonProfile p) => Imported(p.MoonName) ||
        (p.MoonId > 0 && _state.EsiKnownMoonIds.Contains(p.MoonId)) ||
        (p.StructureId > 0 && _state.EsiKnownStructureIds.Contains(p.StructureId));
    private bool VisiblePull(MoonPullRecord p) => Imported(p.MoonName) ||
        (p.MoonId > 0 && _state.EsiKnownMoonIds.Contains(p.MoonId)) ||
        (p.StructureId > 0 && _state.EsiKnownStructureIds.Contains(p.StructureId));
    private bool RecentlyMined(MoonPullRecord pull, DateTimeOffset now) =>
        _state.LedgerHistory.Values.Any(r => r.PullId == pull.Id && r.VolumeM3 > 0 &&
            r.Date >= now.UtcDateTime.Date.AddDays(-1));
    private async Task SaveStateAsync()
    {
        string temp = _stateFile + ".tmp";
        string json = JsonSerializer.Serialize(_state, _json);
        await File.WriteAllTextAsync(temp, json);
        File.Move(temp, _stateFile, true);
    }

    private DateTimeOffset NextSortTime(string pullId)
    {
        if (!_state.Pulls.TryGetValue(pullId, out MoonPullRecord? pull))
            return DateTimeOffset.MaxValue;
        return pull.SeenInLatestExtractionList
            ? pull.ChunkArrivalUtc
            : pull.EstimatedFieldExpiryUtc ?? DateTimeOffset.MaxValue;
    }

    private static int StatusOrder(string status) => status switch
    {
        "TARGET LEFT" => 0,
        "READY" => 1,
        "FIELD ACTIVE" => 2,
        "SCHEDULED" => 3,
        _ => 4
    };

    private static string PullId(EsiMoonExtraction extraction)
    {
        return extraction.StructureId.ToString(CultureInfo.InvariantCulture) +
            ":" + extraction.ExtractionStartTime.UtcDateTime.Ticks
                .ToString(CultureInfo.InvariantCulture);
    }

    private static string DateAndRelative(
        DateTimeOffset value,
        DateTimeOffset now)
    {
        TimeSpan delta = value - now;
        string direction = delta >= TimeSpan.Zero ? "in " : "";
        string suffix = delta < TimeSpan.Zero ? " ago" : "";
        return value.ToLocalTime().ToString("dd MMM HH:mm") +
            " | " + direction + FormatDuration(delta.Duration()) + suffix;
    }

    private static string FormatDuration(TimeSpan span)
    {
        if (span.TotalDays >= 1)
            return $"{(int)span.TotalDays}d {span.Hours}h";
        if (span.TotalHours >= 1)
            return $"{(int)span.TotalHours}h {span.Minutes}m";
        return $"{Math.Max(0, span.Minutes)}m";
    }

    public static string FormatM3(double value)
    {
        if (value >= 1_000_000)
            return $"{value / 1_000_000:0.00}M m3";
        if (value >= 1_000)
            return $"{value / 1_000:0.0}K m3";
        return $"{value:0} m3";
    }

    private static string FormatCompact(double value)
    {
        if (value >= 1_000_000_000)
            return $"{value / 1_000_000_000:0.00}B";
        if (value >= 1_000_000)
            return $"{value / 1_000_000:0.00}M";
        if (value >= 1_000)
            return $"{value / 1_000:0.0}K";
        return $"{value:0}";
    }

    private static string FormatIsk(double value)
    {
        if (value >= 1_000_000_000)
            return $"{value / 1_000_000_000:0.00}B ISK";
        if (value >= 1_000_000)
            return $"{value / 1_000_000:0.00}M ISK";
        if (value >= 1_000)
            return $"{value / 1_000:0.0}K ISK";
        return $"{value:0} ISK";
    }

    private static string ProfileOreSummary(MoonProfile profile)
    {
        if (!profile.ProfileConfigured)
            return "UNCONFIGURED - optional CSV ore profile";
        var parts = new List<string>();
        if (profile.ZeolitesPercent > 0)
            parts.Add($"ZEO {profile.ZeolitesPercent:0.#}%");
        if (profile.SylvitePercent > 0)
            parts.Add($"SYL {profile.SylvitePercent:0.#}%");
        if (profile.BitumensPercent > 0)
            parts.Add($"BIT {profile.BitumensPercent:0.#}%");
        if (profile.CoesitePercent > 0)
            parts.Add($"COE {profile.CoesitePercent:0.#}%");
        return parts.Count == 0 ? "NO R4 ORE PROFILE" : string.Join("  |  ", parts);
    }

    public double EstimateMiningRateM3PerSecond { get; set; } = 50;
    private MoonOreRowView[] BuildOreRows(
        MoonProfile profile,
        MoonPullRecord? pull)
    {
        double MinedAmount(string family) => pull == null
            ? 0
            : Mined(pull, family);
        double RemainingAmount(string family) => pull == null
            ? 0
            : RemainingStatic(pull, profile, family);

        var rows = new List<MoonOreRowView>();
        void Add(
            string name,
            string family,
            double percentage,
            string color)
        {
            double mined = MinedAmount(family);
            if (percentage <= 0 && mined <= 0)
                return;
            int baseId = name switch { "Zeolites" => 45490, "Sylvite" => 45491, "Bitumens" => 45492, _ => 45493 };
            var observed = pull?.MinedM3ByOre.Where(n => n.Key.Contains(family, StringComparison.OrdinalIgnoreCase)).OrderByDescending(n => n.Value).Select(n => n.Key).FirstOrDefault();
            int typeId = observed == null ? baseId : _state.TypeNames.FirstOrDefault(t => t.Value.Equals(observed, StringComparison.OrdinalIgnoreCase)).Key;
            if (typeId <= 0) typeId = baseId;
            double volume = _state.TypeVolumes.TryGetValue(typeId, out var unitVolume) && unitVolume > 0 ? unitVolume : 10;
            double? price = _state.TypePrices.TryGetValue(typeId, out var unitPrice) && unitPrice > 0 ? unitPrice / volume : null;
            rows.Add(new MoonOreRowView
            {
                Name = observed ?? name,
                TypeId = typeId,
                InitialM3 = pull == null || !profile.ProfileConfigured ? 0 : Math.Max(0, (pull.ChunkArrivalUtc - pull.ExtractionStartUtc).TotalHours) * PullM3PerHour * percentage / 100,
                RemainingM3 = profile.ProfileConfigured ? RemainingAmount(family) : 0,
                IskPerM3 = price,
                MiningRate = EstimateMiningRateM3PerSecond,
                Color = color,
                Mined = FormatM3(mined),
                Remaining = profile.ProfileConfigured
                    ? FormatM3(RemainingAmount(family))
                    : "Profile needed"
            });
        }

        Add("Zeolites", "zeolit", profile.ZeolitesPercent, "#CE93D8");
        Add("Sylvite", "sylvit", profile.SylvitePercent, "#80CBC4");
        Add("Bitumens", "bitumen", profile.BitumensPercent, "#90CAF9");
        Add("Coesite", "coesite", profile.CoesitePercent, "#FFCC80");
        double? best = rows.Where(r => r.RemainingM3 > 0).Select(r => r.IskPerM3).Max();
        foreach (var row in rows) row.IsBestValue = best.HasValue && row.RemainingM3 > 0 && row.IskPerM3 == best;
        return rows.OrderByDescending(r => r.IskPerM3 ?? -1).ToArray();
    }

    private static double RemainingStatic(
        MoonPullRecord pull,
        MoonProfile profile,
        string family)
    {
        double percentage = family switch
        {
            "zeolit" => profile.ZeolitesPercent,
            "sylvit" => profile.SylvitePercent,
            "bitumen" => profile.BitumensPercent,
            "coesite" => profile.CoesitePercent,
            _ => 0
        };
        double hours = Math.Max(
            0,
            (pull.ChunkArrivalUtc - pull.ExtractionStartUtc).TotalHours);
        double initial = hours * PullM3PerHour * percentage / 100.0;
        double mined = Mined(pull, family);
        double removed = mined *
            (1.0 + Math.Max(0, profile.WastePercent) / 100.0);
        return Math.Max(0, initial - removed);
    }

    private static string OreBreakdown(
        double zeolites,
        double sylvite,
        double bitumens,
        double coesite)
    {
        var parts = new List<string>();
        if (zeolites > 0) parts.Add("Zeo " + FormatM3(zeolites));
        if (sylvite > 0) parts.Add("Syl " + FormatM3(sylvite));
        if (bitumens > 0) parts.Add("Bit " + FormatM3(bitumens));
        if (coesite > 0) parts.Add("Coe " + FormatM3(coesite));
        return parts.Count == 0 ? "-" : string.Join("  |  ", parts);
    }

    private static MoonProfile CloneProfile(MoonProfile source)
    {
        return new MoonProfile
        {
            MoonId = source.MoonId,
            StructureId = source.StructureId,
            MoonName = source.MoonName,
            StructureName = source.StructureName,
            SystemId = source.SystemId,
            SystemName = source.SystemName,
            ProfileConfigured = source.ProfileConfigured,
            ZeolitesPercent = source.ZeolitesPercent,
            SylvitePercent = source.SylvitePercent,
            BitumensPercent = source.BitumensPercent,
            CoesitePercent = source.CoesitePercent,
            FieldLifetimeHours = source.FieldLifetimeHours,
            WastePercent = source.WastePercent
        };
    }

    private static void ApplyComposition(
        MoonProfile destination,
        MoonProfile source)
    {
        destination.ZeolitesPercent = Clamp(source.ZeolitesPercent, 0, 100);
        destination.SylvitePercent = Clamp(source.SylvitePercent, 0, 100);
        destination.BitumensPercent = Clamp(source.BitumensPercent, 0, 100);
        destination.CoesitePercent = Clamp(source.CoesitePercent, 0, 100);
        destination.FieldLifetimeHours = Clamp(source.FieldLifetimeHours, 1, 168);
        destination.WastePercent = Clamp(source.WastePercent, 0, 100);
        destination.ProfileConfigured = true;
        destination.StructureName = First(
            source.StructureName, destination.StructureName);
        destination.SystemName = First(
            destination.SystemName, source.SystemName);
    }

    private static string NormalizeMoonName(string? value)
    {
        string normalized = Regex.Replace(
            (value ?? "").Trim().ToLowerInvariant(),
            @"\bmoon\s+0+(\d+)\b", "moon $1");
        var result = new StringBuilder(normalized.Length);
        foreach (char character in normalized)
        {
            if (char.IsLetterOrDigit(character))
                result.Append(character);
        }
        return result.ToString();
    }

    private static double Clamp(double value, double min, double max)
    {
        return Math.Max(min, Math.Min(max, value));
    }

    private static string First(string? primary, string? fallback)
    {
        return !string.IsNullOrWhiteSpace(primary)
            ? primary
            : fallback ?? "";
    }

    private static string TrimBody(string body)
    {
        body = body.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return body.Length <= 180 ? body : body[..180];
    }

    public void Dispose()
    {
        _http.Dispose();
        _gate.Dispose();
    }

    private sealed class EsiRequestException : Exception
    {
        public EsiRequestException(HttpStatusCode statusCode, string message)
            : base(message)
        {
            StatusCode = statusCode;
        }

        public HttpStatusCode StatusCode { get; }
    }
}
